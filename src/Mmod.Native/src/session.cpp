#include "mmod_native.h"
#include "gpu_blend.h"
#include "frame_processing.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstring>
#include <memory>
#include <string>
#include <vector>

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <mferror.h>
#include <wrl/client.h>

#pragma comment(lib, "mfplat.lib")
#pragma comment(lib, "mfreadwrite.lib")
#pragma comment(lib, "mfuuid.lib")
#pragma comment(lib, "ole32.lib")

using Microsoft::WRL::ComPtr;

struct MmodSession {
  int32_t width = 0;
  int32_t height = 0;
  int32_t blend_frames = 1;
  float exposure = 0.5f;
  int32_t output_fps = 60;
  int32_t encoder = MmodEncoder_Auto;
  std::wstring output_path;

  int32_t frames_submitted = 0;
  int32_t frames_output = 0;
  int32_t frames_total_estimate = 0;
  std::vector<float> weights;
  std::vector<float> accumulator; // RGB float 0-255 (CPU fallback)
  std::vector<uint8_t> output_bgra;

  GpuBlendContext* gpu = nullptr;
  bool use_gpu = false;

  // Quality processing (new).
  std::vector<MmodEffectDescV1> effects;
  int32_t target_bitrate = 0;  // >0 overrides auto estimation
  int32_t motion_blur_mode = MmodMotionBlur_LegacyGaussianExposure;
  float shutter_angle = 270.0f;
  bool svr_linear = false;
  float svr_phase = 0.0f;
  float svr_phase_step = 0.0f;
  std::array<float, 256> svr_linear_rgb{};
  FrameProcessingState* cpu_processing = nullptr;  // CPU fallback processing
  bool processing_effects_enabled = false;
  bool processing_cpu_fallback = false;

  ComPtr<IMFSinkWriter> writer;
  DWORD writer_stream = 0;
  bool writer_ready = false;
  bool finished = false;
  int32_t fault = MmodError_Ok;
  std::string last_error;
  LONGLONG sample_time = 0;
  LONGLONG sample_duration = 0;
  bool com_initialized = false;
  DWORD init_thread_id = 0;

  ~MmodSession() {
    writer.Reset();
    if (gpu) {
      GpuBlendDestroy(gpu);
      gpu = nullptr;
    }
    if (cpu_processing) {
      FrameProcessingDestroy(cpu_processing);
      cpu_processing = nullptr;
    }
  }
};

namespace {

struct ScopedComMf {
  bool com_initialized = false;
  bool mf_started = false;

  bool Init() {
    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (SUCCEEDED(hr)) {
      com_initialized = true;
    } else if (hr != RPC_E_CHANGED_MODE) {
      return false;
    }

    hr = MFStartup(MF_VERSION);
    if (FAILED(hr)) {
      if (com_initialized) {
        CoUninitialize();
        com_initialized = false;
      }
      return false;
    }
    mf_started = true;
    return true;
  }

  ~ScopedComMf() {
    if (mf_started) {
      MFShutdown();
    }
    if (com_initialized) {
      CoUninitialize();
    }
  }
};

} // namespace

static std::vector<float> BuildWeights(int blend_frames, float exposure) {
  std::vector<float> weights(static_cast<size_t>(std::max(1, blend_frames)), 1.0f);
  if (blend_frames <= 1) {
    return weights;
  }

  const float sigma = std::max(0.05f, exposure) * static_cast<float>(blend_frames) * 0.5f;
  const float center = (static_cast<float>(blend_frames) - 1.0f) * 0.5f;
  float sum = 0.0f;
  for (int i = 0; i < blend_frames; ++i) {
    const float x = static_cast<float>(i) - center;
    weights[static_cast<size_t>(i)] = std::exp(-(x * x) / (2.0f * sigma * sigma));
    sum += weights[static_cast<size_t>(i)];
  }
  if (sum > 0.0f) {
    for (float& w : weights) {
      w /= sum;
    }
  }
  return weights;
}

/* Physically simple centered box window: activeSamples ≈ N * angle / 360,
   placed at the middle of the window, normalized to sum 1. */
static std::vector<float> BuildShutterWeights(int blend_frames, float shutter_angle) {
  const int n = std::max(1, blend_frames);
  std::vector<float> weights(static_cast<size_t>(n), 0.0f);
  const float angle = std::clamp(shutter_angle, 180.0f, 360.0f);
  int active = static_cast<int>(std::lround(n * angle / 360.0f));
  active = std::clamp(active, 1, n);

  const int start = (n - active) / 2;  // centered
  const float w = 1.0f / static_cast<float>(active);
  for (int i = 0; i < active; ++i) {
    weights[static_cast<size_t>(start + i)] = w;
  }
  return weights;
}

static bool ClearAccumulator(MmodSession* session) {
  if (session->use_gpu && session->gpu) {
    return GpuBlendResetWindow(session->gpu);
  }
  std::fill(session->accumulator.begin(), session->accumulator.end(), 0.0f);
  return true;
}

static bool AccumulateFrame(MmodSession* session, const uint8_t* bgra, int32_t stride, float weight) {
  if (session->use_gpu && session->gpu) {
    return GpuBlendAccumulate(session->gpu, bgra, stride, weight);
  }
  const int width = session->width;
  const int height = session->height;
  for (int y = 0; y < height; ++y) {
    const uint8_t* row = bgra + static_cast<size_t>(y) * static_cast<size_t>(stride);
    for (int x = 0; x < width; ++x) {
      const size_t pi = (static_cast<size_t>(y) * static_cast<size_t>(width) + static_cast<size_t>(x)) * 3u;
      const size_t bi = static_cast<size_t>(x) * 4u;
      if (session->svr_linear) {
        const auto& linear = session->svr_linear_rgb;
        session->accumulator[pi + 0] += linear[row[bi + 2]] * weight;
        session->accumulator[pi + 1] += linear[row[bi + 1]] * weight;
        session->accumulator[pi + 2] += linear[row[bi + 0]] * weight;
      } else {
        session->accumulator[pi + 0] += static_cast<float>(row[bi + 2]) * weight;
        session->accumulator[pi + 1] += static_cast<float>(row[bi + 1]) * weight;
        session->accumulator[pi + 2] += static_cast<float>(row[bi + 0]) * weight;
      }
    }
  }
  return true;
}

static bool PackOutputBgra(MmodSession* session) {
  if (session->use_gpu && session->gpu) {
    // A failed readback leaves output_bgra holding the PREVIOUS frame. It must
    // not reach WriteSample, which would disguise a GPU fault as a valid CFR duplicate.
    return GpuBlendPack(session->gpu, session->output_bgra);
  }
  const size_t pixels = static_cast<size_t>(session->width) * static_cast<size_t>(session->height);
  session->output_bgra.resize(pixels * 4u);
  if (session->svr_linear) {
    constexpr float inverse_gamma = 1.0f / 2.2f;
    for (size_t i = 0; i < pixels; ++i) {
      for (size_t channel = 0; channel < 3; ++channel) {
        const float linear = std::clamp(session->accumulator[i * 3u + channel], 0.0f, 1.0f);
        session->output_bgra[i * 4u + (2 - channel)] =
            static_cast<uint8_t>(std::lround(std::pow(linear, inverse_gamma) * 255.0f));
      }
      session->output_bgra[i * 4u + 3] = 255;
    }
    return true;
  }
  for (size_t i = 0; i < pixels; ++i) {
    const float r = std::clamp(session->accumulator[i * 3u + 0], 0.0f, 255.0f);
    const float g = std::clamp(session->accumulator[i * 3u + 1], 0.0f, 255.0f);
    const float b = std::clamp(session->accumulator[i * 3u + 2], 0.0f, 255.0f);
    session->output_bgra[i * 4u + 0] = static_cast<uint8_t>(b);
    session->output_bgra[i * 4u + 1] = static_cast<uint8_t>(g);
    session->output_bgra[i * 4u + 2] = static_cast<uint8_t>(r);
    session->output_bgra[i * 4u + 3] = 255;
  }
  return true;
}

/* Runs the quality pipeline on the accumulated window before packing.
   With no enabled effects this is a no-op (old fast path). */
static bool ProcessOutputFrame(MmodSession* session) {
  if (!session->processing_effects_enabled) return true;
  if (session->use_gpu && session->gpu) {
    return GpuBlendProcess(session->gpu);
  }
  if (session->cpu_processing) {
    return FrameProcessingApply(session->cpu_processing, session->accumulator.data(),
                                session->effects.data(),
                                static_cast<int32_t>(session->effects.size()));
  }
  return true;
}

static HRESULT ConfigureSinkWriter(MmodSession* session) {
  ComPtr<IMFAttributes> attrs;
  HRESULT hr = MFCreateAttributes(&attrs, 2);
  if (FAILED(hr)) return hr;
  // Blending remains GPU accelerated when D3D11 is available. Prefer the
  // deterministic system H.264 encoder here: some display-driver MFTs block
  // indefinitely for offline RGB32 input instead of reporting unsupported.
  attrs->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, FALSE);
  attrs->SetUINT32(MF_SINK_WRITER_DISABLE_THROTTLING, TRUE);

  hr = MFCreateSinkWriterFromURL(session->output_path.c_str(), nullptr, attrs.Get(), &session->writer);
  if (FAILED(hr)) {
    return hr;
  }

  ComPtr<IMFMediaType> out_type;
  hr = MFCreateMediaType(&out_type);
  if (FAILED(hr)) return hr;
  hr = out_type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
  if (FAILED(hr)) return hr;
  hr = out_type->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
  if (FAILED(hr)) return hr;
  // About one bit per pixel at 60 fps: 1080p reaches the 120 Mbps ceiling
  // (roughly 900 MB/minute), while tiny diagnostic frames remain acceptable
  // to hardware encoders instead of requesting an impossible 120 Mbps profile.
  UINT32 bitrate = 0;
  if (session->target_bitrate > 0) {
    bitrate = static_cast<UINT32>(std::clamp<int64_t>(session->target_bitrate, 1'000'000, 120'000'000));
  } else {
    const uint64_t scaled_bitrate = static_cast<uint64_t>(session->width) *
        static_cast<uint64_t>(session->height) * static_cast<uint64_t>(session->output_fps);
    bitrate = static_cast<UINT32>(std::clamp<uint64_t>(scaled_bitrate, 2'000'000, 120'000'000));
  }
  hr = out_type->SetUINT32(MF_MT_AVG_BITRATE, bitrate);
  if (FAILED(hr)) return hr;
  hr = out_type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
  if (FAILED(hr)) return hr;
  hr = MFSetAttributeSize(out_type.Get(), MF_MT_FRAME_SIZE, session->width, session->height);
  if (FAILED(hr)) return hr;
  hr = MFSetAttributeRatio(out_type.Get(), MF_MT_FRAME_RATE, session->output_fps, 1);
  if (FAILED(hr)) return hr;
  hr = MFSetAttributeRatio(out_type.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
  if (FAILED(hr)) return hr;
  // The game/TGA path supplies standard SDR sRGB-like pixels. Describe the
  // encoded H.264 stream explicitly as Rec.709 limited-range video so players
  // and editors do not have to guess the matrix, transfer curve or levels.
  hr = out_type->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709);
  if (FAILED(hr)) return hr;
  hr = out_type->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_709);
  if (FAILED(hr)) return hr;
  hr = out_type->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709);
  if (FAILED(hr)) return hr;
  hr = out_type->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235);
  if (FAILED(hr)) return hr;

  hr = session->writer->AddStream(out_type.Get(), &session->writer_stream);
  if (FAILED(hr)) return hr;

  ComPtr<IMFMediaType> in_type;
  hr = MFCreateMediaType(&in_type);
  if (FAILED(hr)) return hr;
  hr = in_type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
  if (FAILED(hr)) return hr;
  hr = in_type->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_RGB32);
  if (FAILED(hr)) return hr;
  hr = in_type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
  if (FAILED(hr)) return hr;
  hr = MFSetAttributeSize(in_type.Get(), MF_MT_FRAME_SIZE, session->width, session->height);
  if (FAILED(hr)) return hr;
  hr = MFSetAttributeRatio(in_type.Get(), MF_MT_FRAME_RATE, session->output_fps, 1);
  if (FAILED(hr)) return hr;
  hr = MFSetAttributeRatio(in_type.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
  if (FAILED(hr)) return hr;
  hr = in_type->SetUINT32(MF_MT_DEFAULT_STRIDE, session->width * 4);
  if (FAILED(hr)) return hr;
  hr = in_type->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709);
  if (FAILED(hr)) return hr;
  hr = in_type->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_709);
  if (FAILED(hr)) return hr;
  hr = in_type->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709);
  if (FAILED(hr)) return hr;
  hr = in_type->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_0_255);
  if (FAILED(hr)) return hr;

  hr = session->writer->SetInputMediaType(session->writer_stream, in_type.Get(), nullptr);
  if (FAILED(hr)) return hr;

  hr = session->writer->BeginWriting();
  if (FAILED(hr)) return hr;

  session->sample_duration = 10'000'000LL / std::max(1, session->output_fps);
  session->sample_time = 0;
  session->writer_ready = true;
  return S_OK;
}

static HRESULT WriteOutputFrame(MmodSession* session) {
  if (!session->writer_ready) {
    const HRESULT hr = ConfigureSinkWriter(session);
    if (FAILED(hr)) {
      return hr;
    }
  }

  if (!ProcessOutputFrame(session)) {
    return MF_E_UNEXPECTED;
  }

  if (!PackOutputBgra(session)) return MF_E_UNEXPECTED;

  const DWORD buffer_size = static_cast<DWORD>(session->output_bgra.size());
  ComPtr<IMFMediaBuffer> buffer;
  HRESULT hr = MFCreateMemoryBuffer(buffer_size, &buffer);
  if (FAILED(hr)) return hr;

  BYTE* data = nullptr;
  hr = buffer->Lock(&data, nullptr, nullptr);
  if (FAILED(hr)) return hr;
  // Positive MF_MT_DEFAULT_STRIDE means top-down; keep accumulator orientation.
  std::memcpy(data, session->output_bgra.data(), buffer_size);
  buffer->Unlock();
  hr = buffer->SetCurrentLength(buffer_size);
  if (FAILED(hr)) return hr;

  ComPtr<IMFSample> sample;
  hr = MFCreateSample(&sample);
  if (FAILED(hr)) return hr;
  hr = sample->AddBuffer(buffer.Get());
  if (FAILED(hr)) return hr;
  hr = sample->SetSampleTime(session->sample_time);
  if (FAILED(hr)) return hr;
  hr = sample->SetSampleDuration(session->sample_duration);
  if (FAILED(hr)) return hr;

  hr = session->writer->WriteSample(session->writer_stream, sample.Get());
  if (FAILED(hr)) return hr;

  session->sample_time += session->sample_duration;
  session->frames_output += 1;
  return S_OK;
}

extern "C" MMOD_API const char* mmod_error_string(int32_t error) {
  switch (error) {
    case MmodError_Ok: return "ok";
    case MmodError_InvalidArg: return "invalid argument";
    case MmodError_OutOfMemory: return "out of memory";
    case MmodError_NotImplemented: return "not implemented";
    case MmodError_SubmitFailed: return "submit failed";
    case MmodError_EncodeFailed: return "encode failed";
    case MmodError_IoFailed: return "io failed";
    case MmodError_DecodeFailed: return "decode failed";
    case MmodError_ComFailed: return "com/media foundation failed";
    case MmodError_ProcessingInitFailed: return "quality processing init failed";
    case MmodError_ProcessingFailed: return "quality processing failed";
    case MmodError_UnsupportedEffect: return "unsupported quality effect";
    case MmodError_ProcessingFallbackCpu: return "quality processing fell back to cpu";
    default: return "unknown";
  }
}

/* Shared session setup from desc. Returns MmodError code; on success the GPU
   path is configured with effects, or the session falls back to CPU. */
static int32_t InitSessionFromDesc(MmodSession* session, const MmodSessionDesc* desc) {
  session->width = desc->width;
  session->height = desc->height;
  session->blend_frames = std::max(1, desc->blend_frames);
  session->exposure = desc->exposure;
  session->output_fps = desc->output_fps > 0 ? desc->output_fps : 60;
  session->encoder = desc->encoder;
  session->output_path = desc->output_path;

  session->target_bitrate = std::max(0, desc->target_bitrate);
  session->motion_blur_mode = desc->motion_blur_mode;
  session->shutter_angle = std::clamp(desc->shutter_angle, 180.0f, 360.0f);

  if (desc->effects && desc->effect_count > 0) {
    session->effects.assign(desc->effects, desc->effects + desc->effect_count);
  }
  session->processing_effects_enabled = std::any_of(
      session->effects.begin(), session->effects.end(),
      [](const MmodEffectDescV1& e) {
        return e.enabled && e.effect_type != MmodEffect_None;
      });

  switch (session->motion_blur_mode) {
    case MmodMotionBlur_SvrExposure:
      if (session->processing_effects_enabled || !std::isfinite(session->exposure) ||
          session->exposure < 0.0f || session->exposure > 1.0f) {
        return MmodError_InvalidArg;
      }
      session->svr_linear = session->blend_frames > 1 && session->exposure > 0.0f;
      if (session->svr_linear) {
        const float fps = static_cast<float>(session->output_fps);
        session->svr_phase_step = (1.0f / (fps * session->blend_frames)) / (1.0f / fps);
        for (size_t i = 0; i < session->svr_linear_rgb.size(); ++i) {
          session->svr_linear_rgb[i] = std::pow(static_cast<float>(i) / 255.0f, 2.2f);
        }
      } else {
        // At zero exposure use a single instantaneous sample at the end.
        session->weights.assign(static_cast<size_t>(session->blend_frames), 0.0f);
        session->weights.back() = 1.0f;
      }
      break;
    case MmodMotionBlur_ShutterAngle:
      session->weights = BuildShutterWeights(session->blend_frames, session->shutter_angle);
      break;
    default:
      session->weights = BuildWeights(session->blend_frames, session->exposure);
      break;
  }
  session->accumulator.assign(static_cast<size_t>(session->width) * static_cast<size_t>(session->height) * 3u, 0.0f);

  session->gpu = GpuBlendCreate(session->width, session->height, session->svr_linear);
  session->use_gpu = session->gpu != nullptr;

  if (session->processing_effects_enabled) {
    char err[256] = {0};
    bool gpu_ok = session->use_gpu &&
        GpuBlendConfigureEffects(session->gpu, session->effects.data(),
                                 static_cast<int32_t>(session->effects.size()),
                                 err, sizeof(err));
    if (gpu_ok && GpuBlendHasEnabledEffects(session->gpu)) {
      return MmodError_Ok;
    }
    // GPU processing unavailable (no device or effect init failed): fall back
    // to the CPU pipeline so enabled effects never silently disappear.
    if (session->gpu) {
      GpuBlendDestroy(session->gpu);
      session->gpu = nullptr;
      session->use_gpu = false;
    }
    session->cpu_processing = FrameProcessingCreate(session->width, session->height);
    if (!session->cpu_processing) {
      return MmodError_ProcessingInitFailed;
    }
    session->processing_cpu_fallback = true;
  }
  return MmodError_Ok;
}

extern "C" MMOD_API MmodSession* mmod_session_create(const MmodSessionDesc* desc, int32_t* out_error) {
  if (out_error) *out_error = MmodError_Ok;
  if (!desc || desc->width <= 0 || desc->height <= 0 || !desc->output_path) {
    if (out_error) *out_error = MmodError_InvalidArg;
    return nullptr;
  }

  HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
  const bool need_uninit = SUCCEEDED(hr);
  if (hr == RPC_E_CHANGED_MODE) {
    // Already initialized differently; continue.
  } else if (FAILED(hr) && hr != S_FALSE) {
    if (out_error) *out_error = MmodError_ComFailed;
    return nullptr;
  }

  hr = MFStartup(MF_VERSION);
  if (FAILED(hr)) {
    if (need_uninit) CoUninitialize();
    if (out_error) *out_error = MmodError_ComFailed;
    return nullptr;
  }

  auto session = std::make_unique<MmodSession>();
  session->com_initialized = need_uninit;
  session->init_thread_id = GetCurrentThreadId();
  const int32_t init_error = InitSessionFromDesc(session.get(), desc);
  if (init_error != MmodError_Ok) {
    session.reset();
    MFShutdown();
    if (need_uninit) CoUninitialize();
    if (out_error) *out_error = init_error;
    return nullptr;
  }

  return session.release();
}

extern "C" MMOD_API MmodSession* mmod_session_create_svr(const MmodSessionDesc* desc, int32_t* out_error) {
  if (!desc) return mmod_session_create(nullptr, out_error);
  MmodSessionDesc svr_desc = *desc;
  svr_desc.motion_blur_mode = MmodMotionBlur_SvrExposure;
  return mmod_session_create(&svr_desc, out_error);
}

static bool ResetBlendWindow(MmodSession* session) {
  if (ClearAccumulator(session)) return true;
  session->last_error = GpuBlendGetLastError(session->gpu);
  session->fault = MmodError_SubmitFailed;
  return false;
}

static bool SubmitWeightedFrame(MmodSession* session, const uint8_t* bgra, int32_t stride,
                                float weight, int32_t input_frame) {
  if (AccumulateFrame(session, bgra, stride, weight)) return true;
  session->last_error = "inputFrame=" + std::to_string(input_frame) +
      " blendOffset=" + std::to_string(input_frame % session->blend_frames) +
      " " + GpuBlendGetLastError(session->gpu);
  session->fault = MmodError_SubmitFailed;
  return false;
}

static int32_t WriteSubmittedFrame(MmodSession* session) {
  const HRESULT hr = WriteOutputFrame(session);
  if (SUCCEEDED(hr)) return MmodError_Ok;
  session->last_error = "WriteOutputFrame outputFrame=" + std::to_string(session->frames_output) +
      " submitted=" + std::to_string(session->frames_submitted) +
      " HRESULT=" + std::to_string(static_cast<uint32_t>(hr));
  if (session->gpu) session->last_error += std::string(" ") + GpuBlendGetLastError(session->gpu);
  return session->fault = session->processing_effects_enabled ? MmodError_ProcessingFailed : MmodError_EncodeFailed;
}

/* SVR mosample: integrate the final Exposure fraction of each output period.
   A source frame that crosses a period boundary can contribute to both periods. */
static int32_t SubmitSvrFrame(MmodSession* session, const uint8_t* bgra, int32_t stride) {
  constexpr float min_weight = 1.0f / 255.0f;
  const int32_t input_frame = session->frames_submitted;
  if (input_frame == 0 && !ResetBlendWindow(session)) return session->fault;

  const float old_phase = session->svr_phase;
  const float new_phase = old_phase + session->svr_phase_step;
  const float start = 1.0f - session->exposure;
  const float exposure_scale = 1.0f / session->exposure;
  const float overlap = std::min(new_phase, 1.0f) - std::max(start, old_phase);
  const float weight = overlap > 0.0f ? overlap * exposure_scale : 0.0f;
  if (weight >= min_weight && !SubmitWeightedFrame(session, bgra, stride, weight, input_frame)) {
    return session->fault;
  }

  ++session->frames_submitted;
  session->svr_phase = new_phase;
  if (new_phase < 1.0f) return MmodError_Ok;

  if (WriteSubmittedFrame(session) != MmodError_Ok || !ResetBlendWindow(session)) {
    return session->fault;
  }
  session->svr_phase -= 1.0f;
  const float remainder = session->svr_phase;
  if (remainder > min_weight && remainder > start) {
    const float carry = (remainder - start) * exposure_scale;
    if (carry >= min_weight && !SubmitWeightedFrame(session, bgra, stride, carry, input_frame)) {
      return session->fault;
    }
  }
  return MmodError_Ok;
}

extern "C" MMOD_API int32_t mmod_session_submit_bgra(MmodSession* session, const uint8_t* bgra, int32_t stride) {
  if (!session || !bgra || session->finished) return MmodError_InvalidArg;
  if (session->fault != MmodError_Ok) return session->fault;
  if (stride < session->width * 4) return MmodError_InvalidArg;
  if (session->svr_linear) return SubmitSvrFrame(session, bgra, stride);

  const int index_in_window = session->frames_submitted % session->blend_frames;
  if (index_in_window == 0 && !ResetBlendWindow(session)) return session->fault;

  const float weight = session->weights[static_cast<size_t>(index_in_window)];
  if (session->motion_blur_mode != MmodMotionBlur_SvrExposure || weight > 0.0f) {
    if (!SubmitWeightedFrame(session, bgra, stride, weight, session->frames_submitted)) return session->fault;
  }

  ++session->frames_submitted;
  return session->frames_submitted % session->blend_frames == 0
      ? WriteSubmittedFrame(session)
      : MmodError_Ok;
}

extern "C" MMOD_API int32_t mmod_session_finish(MmodSession* session) {
  if (!session) return MmodError_InvalidArg;
  // A partially applied window cannot be resumed or finalized as a success.
  if (session->fault != MmodError_Ok) return session->fault;
  session->finished = true;

  // Finalize completed output frames and discard any unfinished exposure.
  if (session->writer_ready && session->writer) {
    const HRESULT hr = session->writer->Finalize();
    session->writer.Reset();
    session->writer_ready = false;
    if (FAILED(hr)) {
      session->last_error = "Finalize HRESULT=" + std::to_string(static_cast<uint32_t>(hr));
      return session->fault = MmodError_EncodeFailed;
    }
  } else if (session->frames_output == 0) {
    return MmodError_EncodeFailed;
  }

  return MmodError_Ok;
}

extern "C" MMOD_API const char* mmod_session_get_last_error(MmodSession* session) {
  return session ? session->last_error.c_str() : "Session missing";
}

extern "C" MMOD_API void mmod_session_destroy(MmodSession* session) {
  if (!session) return;
  const bool should_uninit_com =
      session->com_initialized && session->init_thread_id == GetCurrentThreadId();
  delete session;
  MFShutdown();
  if (should_uninit_com) {
    CoUninitialize();
  }
}

extern "C" MMOD_API int32_t mmod_session_get_processing_status(MmodSession* session, int32_t* out_effects_enabled, int32_t* out_using_cpu_fallback) {
  if (!session) return MmodError_InvalidArg;
  if (out_effects_enabled) *out_effects_enabled = session->processing_effects_enabled ? 1 : 0;
  if (out_using_cpu_fallback) *out_using_cpu_fallback = session->processing_cpu_fallback ? 1 : 0;
  return MmodError_Ok;
}

extern "C" MMOD_API int32_t mmod_session_get_backends(MmodSession* session, int32_t* out_abi_version, int32_t* out_processing, int32_t* out_encoder) {
  if (!session) return MmodError_InvalidArg;
  if (out_abi_version) *out_abi_version = MMOD_BACKENDS_ABI_VERSION;
  if (out_processing) {
    if (!session->processing_effects_enabled) {
      *out_processing = MmodProcessing_Disabled;
    } else if (session->processing_cpu_fallback) {
      *out_processing = MmodProcessing_CpuFallback;
    } else if (session->use_gpu && session->gpu) {
      *out_processing = MmodProcessing_Gpu;
    } else {
      *out_processing = MmodProcessing_Unknown;
    }
  }
  if (out_encoder) {
    /* The live capture path disables hardware MFTs (see ConfigureSinkWriter),
       so the actual encoding path is the system software H.264 encoder. */
    *out_encoder = MmodEncoderBackend_Software;
  }
  return MmodError_Ok;
}

extern "C" MMOD_API int32_t mmod_session_get_progress(MmodSession* session, int32_t* out_done, int32_t* out_total) {
  if (!session) return MmodError_InvalidArg;
  if (out_done) *out_done = session->frames_output;
  if (out_total) {
    if (session->frames_total_estimate > 0) {
      *out_total = session->frames_total_estimate;
    } else {
      *out_total = session->frames_submitted / std::max(1, session->blend_frames);
      if (*out_total < session->frames_output) *out_total = session->frames_output;
    }
  }
  return MmodError_Ok;
}

static std::vector<std::wstring> SplitInputPaths(const wchar_t* value) {
  std::vector<std::wstring> paths;
  std::wstring input(value ? value : L"");
  size_t start = 0;
  while (start <= input.size()) {
    const size_t end = input.find(L'|', start);
    const auto path = input.substr(start, end == std::wstring::npos ? input.size() - start : end - start);
    if (!path.empty()) paths.push_back(path);
    if (end == std::wstring::npos) break;
    start = end + 1;
  }
  return paths;
}

static bool CompatibleH264StreamTypes(IMFMediaType* expected, IMFMediaType* actual) {
  if (!expected || !actual) return false;
  GUID expected_major{}, actual_major{}, expected_subtype{}, actual_subtype{};
  if (FAILED(expected->GetGUID(MF_MT_MAJOR_TYPE, &expected_major)) ||
      FAILED(actual->GetGUID(MF_MT_MAJOR_TYPE, &actual_major)) ||
      expected_major != actual_major || expected_major != MFMediaType_Video ||
      FAILED(expected->GetGUID(MF_MT_SUBTYPE, &expected_subtype)) ||
      FAILED(actual->GetGUID(MF_MT_SUBTYPE, &actual_subtype)) ||
      expected_subtype != actual_subtype || expected_subtype != MFVideoFormat_H264) {
    return false;
  }

  UINT32 expected_width = 0, expected_height = 0, actual_width = 0, actual_height = 0;
  UINT32 expected_rate_num = 0, expected_rate_den = 0, actual_rate_num = 0, actual_rate_den = 0;
  if (FAILED(MFGetAttributeSize(expected, MF_MT_FRAME_SIZE, &expected_width, &expected_height)) ||
      FAILED(MFGetAttributeSize(actual, MF_MT_FRAME_SIZE, &actual_width, &actual_height)) ||
      expected_width != actual_width || expected_height != actual_height ||
      FAILED(MFGetAttributeRatio(expected, MF_MT_FRAME_RATE, &expected_rate_num, &expected_rate_den)) ||
      FAILED(MFGetAttributeRatio(actual, MF_MT_FRAME_RATE, &actual_rate_num, &actual_rate_den)) ||
      static_cast<uint64_t>(expected_rate_num) * actual_rate_den !=
          static_cast<uint64_t>(actual_rate_num) * expected_rate_den) {
    return false;
  }

  // IsEqual also compares per-file metadata such as average bitrate and the
  // MPEG sequence-header blob. Those may legitimately differ between clips
  // emitted by the same encoder and must not reject a stream-copy concat.
  return true;
}

extern "C" MMOD_API int32_t mmod_concat_video_files(const wchar_t* input_paths, const wchar_t* output_path, int32_t* out_error) {
  if (out_error) *out_error = MmodError_Ok;
  const auto paths = SplitInputPaths(input_paths);
  if (paths.empty() || !output_path || !*output_path) {
    if (out_error) *out_error = MmodError_InvalidArg;
    return MmodError_InvalidArg;
  }
  ScopedComMf com_mf;
  if (!com_mf.Init()) {
    if (out_error) *out_error = MmodError_ComFailed;
    return MmodError_ComFailed;
  }

  HRESULT hr = S_OK;
  ComPtr<IMFSinkWriter> writer;
  DWORD output_stream = 0;
  ComPtr<IMFMediaType> expected_type;
  LONGLONG output_time = 0;
  bool writer_started = false;

  for (const auto& path : paths) {
    ComPtr<IMFSourceReader> reader;
    hr = MFCreateSourceReaderFromURL(path.c_str(), nullptr, &reader);
    if (FAILED(hr)) break;
    reader->SetStreamSelection((DWORD)MF_SOURCE_READER_ALL_STREAMS, FALSE);
    reader->SetStreamSelection((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, TRUE);
    ComPtr<IMFMediaType> type;
    hr = reader->GetNativeMediaType((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, 0, &type);
    if (FAILED(hr)) break;
    GUID subtype{};
    if (FAILED(type->GetGUID(MF_MT_SUBTYPE, &subtype)) || subtype != MFVideoFormat_H264) { hr = MF_E_INVALIDMEDIATYPE; break; }

    if (!writer_started) {
      expected_type = type;
      hr = MFCreateSinkWriterFromURL(output_path, nullptr, nullptr, &writer);
      if (FAILED(hr)) break;
      hr = writer->AddStream(type.Get(), &output_stream);
      if (FAILED(hr)) break;
      hr = writer->SetInputMediaType(output_stream, type.Get(), nullptr);
      if (FAILED(hr)) break;
      hr = writer->BeginWriting();
      if (FAILED(hr)) break;
      writer_started = true;
    } else {
      if (!CompatibleH264StreamTypes(expected_type.Get(), type.Get())) {
        hr = MF_E_INVALIDMEDIATYPE;
        break;
      }
    }

    LONGLONG input_first = -1;
    LONGLONG last_end = output_time;
    while (true) {
      DWORD stream = 0, flags = 0; LONGLONG timestamp = 0; ComPtr<IMFSample> sample;
      hr = reader->ReadSample((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, 0, &stream, &flags, &timestamp, &sample);
      if (FAILED(hr)) break;
      if (flags & MF_SOURCE_READERF_ENDOFSTREAM) break;
      if (!sample) continue;
      LONGLONG sample_time = 0, duration = 0;
      if (FAILED(sample->GetSampleTime(&sample_time))) sample_time = timestamp;
      if (input_first < 0) input_first = sample_time;
      if (FAILED(sample->GetSampleDuration(&duration)) || duration <= 0) duration = 10'000'000LL / 60;
      const LONGLONG adjusted_time = std::max<LONGLONG>(0, output_time + (sample_time - input_first));
      sample->SetSampleTime(adjusted_time);
      sample->SetSampleDuration(duration);
      hr = writer->WriteSample(output_stream, sample.Get());
      if (FAILED(hr)) break;
      last_end = std::max(last_end, adjusted_time + duration);
    }
    if (FAILED(hr)) break;
    output_time = last_end;
  }
  if (SUCCEEDED(hr) && writer_started) hr = writer->Finalize();
  writer.Reset(); expected_type.Reset();
  const int32_t result = SUCCEEDED(hr) && writer_started ? MmodError_Ok : MmodError_EncodeFailed;
  if (out_error) *out_error = result;
  return result;
}

// Signed RGB32 stride of the completed reader output type. Negative means
// bottom-up (DIB origin), positive means top-down. When the type omits the
// stride, fall back to the BITMAPINFOHEADER convention for RGB32 (bottom-up).
static int GetSourceReaderRgb32Stride(IMFSourceReader* reader, UINT32 width) {
  ComPtr<IMFMediaType> type;
  if (SUCCEEDED(reader->GetCurrentMediaType((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, &type))) {
    INT32 stride = 0;
    if (SUCCEEDED(type->GetUINT32(MF_MT_DEFAULT_STRIDE, reinterpret_cast<UINT32*>(&stride))) && stride != 0) {
      return stride;
    }
    LONG bih_stride = 0;
    if (SUCCEEDED(MFGetStrideForBitmapInfoHeader(MFVideoFormat_RGB32.Data1, width, &bih_stride)) && bih_stride != 0) {
      return bih_stride;
    }
  }
  return static_cast<int>(width) * 4;
}

static HRESULT ConfigureSourceReaderRgb32(IMFSourceReader* reader, UINT32* width, UINT32* height) {
  ComPtr<IMFMediaType> partial;
  HRESULT hr = MFCreateMediaType(&partial);
  if (FAILED(hr)) return hr;
  hr = partial->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
  if (FAILED(hr)) return hr;
  hr = partial->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_RGB32);
  if (FAILED(hr)) return hr;
  hr = reader->SetCurrentMediaType((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, nullptr, partial.Get());
  if (FAILED(hr)) return hr;

  ComPtr<IMFMediaType> current;
  hr = reader->GetCurrentMediaType((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, &current);
  if (FAILED(hr)) return hr;
  hr = MFGetAttributeSize(current.Get(), MF_MT_FRAME_SIZE, width, height);
  if (FAILED(hr)) return hr;
  return S_OK;
}

extern "C" MMOD_API int32_t mmod_process_video_file(
    const wchar_t* input_path,
    const MmodSessionDesc* desc,
    MmodProgressFn progress,
    void* progress_user,
    int32_t* out_error) {
  if (out_error) *out_error = MmodError_Ok;
  if (!input_path || !desc || !desc->output_path) {
    if (out_error) *out_error = MmodError_InvalidArg;
    return MmodError_InvalidArg;
  }

  ScopedComMf com_mf;
  if (!com_mf.Init()) {
    if (out_error) *out_error = MmodError_ComFailed;
    return MmodError_ComFailed;
  }

  ComPtr<IMFAttributes> attrs;
  HRESULT hr = MFCreateAttributes(&attrs, 2);
  if (FAILED(hr)) {
    if (out_error) *out_error = MmodError_ComFailed;
    return MmodError_ComFailed;
  }
  attrs->SetUINT32(MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, TRUE);
  attrs->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, TRUE);

  ComPtr<IMFSourceReader> reader;
  hr = MFCreateSourceReaderFromURL(input_path, attrs.Get(), &reader);
  if (FAILED(hr)) {
    if (out_error) *out_error = MmodError_DecodeFailed;
    return MmodError_DecodeFailed;
  }

  reader->SetStreamSelection((DWORD)MF_SOURCE_READER_ALL_STREAMS, FALSE);
  reader->SetStreamSelection((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, TRUE);

  UINT32 width = 0;
  UINT32 height = 0;
  hr = ConfigureSourceReaderRgb32(reader.Get(), &width, &height);
  if (FAILED(hr) || width == 0 || height == 0) {
    // Fallback: read native type size then force RGB32 again.
    ComPtr<IMFMediaType> native;
    if (SUCCEEDED(reader->GetNativeMediaType((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, 0, &native))) {
      MFGetAttributeSize(native.Get(), MF_MT_FRAME_SIZE, &width, &height);
    }
    hr = ConfigureSourceReaderRgb32(reader.Get(), &width, &height);
  }
  if (FAILED(hr) || width == 0 || height == 0) {
    if (out_error) *out_error = MmodError_DecodeFailed;
    return MmodError_DecodeFailed;
  }

  MmodSessionDesc local = *desc;
  local.width = static_cast<int32_t>(width);
  local.height = static_cast<int32_t>(height);
  auto session = std::make_unique<MmodSession>();
  const int32_t init_error = InitSessionFromDesc(session.get(), &local);
  if (init_error != MmodError_Ok) {
    if (out_error) *out_error = init_error;
    return init_error;
  }

  // The reader reports row order via the stride sign: negative stride is
  // bottom-up (video processor disabled/legacy path), positive is top-down
  // (video processor path). Only bottom-up input needs a vertical flip to
  // reach the accumulator's top-down orientation; flipping top-down input
  // turns the synthesized video upside down.
  const bool bottom_up = GetSourceReaderRgb32Stride(reader.Get(), width) < 0;

  // Estimate total output frames from duration if available.
  PROPVARIANT var{};
  PropVariantInit(&var);
  if (SUCCEEDED(reader->GetPresentationAttribute((DWORD)MF_SOURCE_READER_MEDIASOURCE, MF_PD_DURATION, &var)) &&
      var.vt == VT_UI8) {
    const double seconds = static_cast<double>(var.uhVal.QuadPart) / 10'000'000.0;
    const int approx_input = static_cast<int>(seconds * 120.0); // rough; refined while reading
    session->frames_total_estimate = std::max(1, approx_input / session->blend_frames);
  }
  PropVariantClear(&var);

  std::vector<uint8_t> frame_bgra(static_cast<size_t>(width) * height * 4u);
  bool done = false;
  while (!done) {
    DWORD stream_index = 0;
    DWORD flags = 0;
    LONGLONG timestamp = 0;
    ComPtr<IMFSample> sample;
    hr = reader->ReadSample(
        (DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM,
        0,
        &stream_index,
        &flags,
        &timestamp,
        &sample);
    if (FAILED(hr)) {
      if (out_error) *out_error = MmodError_DecodeFailed;
      return MmodError_DecodeFailed;
    }
    if (flags & MF_SOURCE_READERF_ENDOFSTREAM) {
      done = true;
      break;
    }
    if (!sample) {
      continue;
    }

    ComPtr<IMFMediaBuffer> buffer;
    hr = sample->ConvertToContiguousBuffer(&buffer);
    if (FAILED(hr)) {
      // Skipping one decoded sample shifts every later N-frame blend window.
      // Corrupt input is a failure, never a shorter "successful" output.
      if (out_error) *out_error = MmodError_DecodeFailed;
      return MmodError_DecodeFailed;
    }

    BYTE* data = nullptr;
    DWORD max_len = 0;
    DWORD cur_len = 0;
    hr = buffer->Lock(&data, &max_len, &cur_len);
    if (FAILED(hr)) {
      if (out_error) *out_error = MmodError_DecodeFailed;
      return MmodError_DecodeFailed;
    }

    const int stride = static_cast<int>(width) * 4;
    const DWORD expected = static_cast<DWORD>(stride * height);
    if (cur_len >= expected) {
      // Convert to top-down BGRA for the accumulator; flip only bottom-up rows.
      for (UINT32 y = 0; y < height; ++y) {
        const BYTE* src = data +
            static_cast<size_t>(bottom_up ? (height - 1 - y) : y) * static_cast<size_t>(stride);
        uint8_t* dst = frame_bgra.data() + static_cast<size_t>(y) * static_cast<size_t>(stride);
        std::memcpy(dst, src, static_cast<size_t>(stride));
      }
      buffer->Unlock();

      const int32_t submit = mmod_session_submit_bgra(session.get(), frame_bgra.data(), stride);
      if (submit != MmodError_Ok) {
        if (out_error) *out_error = submit;
        return submit;
      }
      if (progress) {
        progress(progress_user, session->frames_output, std::max(session->frames_output, session->frames_total_estimate));
      }
    } else {
      buffer->Unlock();
      if (out_error) *out_error = MmodError_DecodeFailed;
      return MmodError_DecodeFailed;
    }
  }

  const int32_t finish = mmod_session_finish(session.get());
  session.reset();
  if (finish != MmodError_Ok) {
    if (out_error) *out_error = finish;
    return finish;
  }
  if (out_error) *out_error = MmodError_Ok;
  return MmodError_Ok;
}
