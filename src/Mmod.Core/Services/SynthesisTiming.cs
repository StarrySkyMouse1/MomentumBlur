using Mmod.Core.Models;

namespace Mmod.Core.Services;

public static class SynthesisTiming
{
    public static int GetRealtimeBaselineN(int obsCaptureFramerate) =>
        Math.Max(1, ResolveObsFramerateForGate(obsCaptureFramerate) / ProjectConstants.FinalOutputFramerate);

    public static int ResolveObsFramerateForGate(int obsCaptureFramerate)
    {
        if (obsCaptureFramerate < ProjectConstants.ObsFramerateStep)
            return ProjectConstants.ObsFramerateStep;

        var steps = (int)Math.Round(
            obsCaptureFramerate / (double)ProjectConstants.ObsFramerateStep,
            MidpointRounding.AwayFromZero);
        return Math.Max(ProjectConstants.ObsFramerateStep, steps * ProjectConstants.ObsFramerateStep);
    }

    public static int GetSynthesisBlendFrames(int supersamplingN, int obsCaptureFramerate)
    {
        var n = Math.Clamp(supersamplingN, 1, 120);
        var baseline = GetRealtimeBaselineN(obsCaptureFramerate);
        return Math.Max(n, baseline);
    }
}
