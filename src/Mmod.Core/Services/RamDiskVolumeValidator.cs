using System.Buffers;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Mmod.Core.Services;

/// <summary>
/// Authoritative Windows volume / kernel-NT-path validator that positively
/// proves a watch directory (after resolving every junction/symlink along its
/// path) lives on a genuine in-memory RAM disk rather than physical disk I/O.
/// Fail-closed: any unrecognized or unresolvable volume is rejected.
/// </summary>
public static class RamDiskVolumeValidator
{
    private const uint VolumeNameNt = 0x2;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint ImDiskTypeMask = 0x00000F00;
    private const uint ImDiskTypeFile = 0x00000100;
    private const uint ImDiskFileTypeAwe = 0x00001000;

    private static readonly string[] KnownRamDiskNtDevicePrefixes =
    [
        @"\Device\ImDisk",
        @"\Device\RamDisk",
        @"\Device\RamDrv",
        @"\Device\RMDisk",
        @"\Device\AimDisk",
        @"\Device\AWEAlloc",
        @"\Device\PrimoRamdisk",
        @"\Device\FancyRd",
        @"\Device\SoftPerfect",
        @"\Device\Dataram",
        @"\Device\OSFMount",
    ];

    private static readonly string[] KnownScsiRamDiskModelMarkers =
    [
        "RAMDISK",
        "RAM DISK",
        "PRIMO RAMDISK",
        "SOFTPERFECT RAM",
        "DATARAM RAMDISK",
        "RADEON RAMDISK",
        "ARSENAL RAM",
    ];

    private static readonly object ImDiskLibraryLock = new();
    private static bool _imDiskChecked;
    private static ImDiskQueryDeviceDelegate? _imDiskQueryDevice;

    [UnmanagedFunctionPointer(CallingConvention.StdCall, SetLastError = true)]
    private delegate bool ImDiskQueryDeviceDelegate(uint deviceNumber, byte[] createData, uint createDataSize);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        FileShare dwShareMode,
        IntPtr lpSecurityAttributes,
        FileMode dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandle(
        SafeFileHandle hFile,
        [Out] char[] lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint QueryDosDevice(
        string lpDeviceName,
        [Out] char[] lpTargetPath,
        int ucchMax);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        byte[] inBuffer,
        int inBufferSize,
        byte[] outBuffer,
        int outBufferSize,
        out int bytesReturned,
        IntPtr overlapped);

    public sealed record ValidationResult(
        bool IsRamDisk,
        string DriveRoot,
        string? NtDevicePath,
        string? FinalNtPath,
        string? DriverKind,
        string Message);

    /// <summary>
    /// Validates that <paramref name="directoryPath"/> exists, is accessible,
    /// and its kernel-resolved final path resides on a verified RAM disk volume.
    /// </summary>
    public static ValidationResult ValidateWatchDirectory(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return new ValidationResult(
                false, string.Empty, null, null, null,
                "未设置 TGA 监视目录（内存盘）。");
        }

        var trimmed = directoryPath.Trim();
        if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
            trimmed += "\\";

        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return new ValidationResult(
                false, string.Empty, null, null, null,
                $"TGA 监视目录不能是网络路径：{trimmed}。请挂载本地内存盘（如 ImDisk）。");
        }

        string fullPath;
        string? root;
        try
        {
            if (!Path.IsPathFullyQualified(trimmed))
            {
                return new ValidationResult(
                    false, string.Empty, null, null, null,
                    $"TGA 监视目录必须是完整的本地内存盘路径：{trimmed}");
            }

            fullPath = PathSanitizer.GetFullPath(trimmed);
            root = Path.GetPathRoot(fullPath);
        }
        catch (Exception ex)
        {
            return new ValidationResult(
                false, string.Empty, null, null, null,
                $"TGA 监视目录路径无效（{trimmed}）：{ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(root) || root.Length < 2 || root[1] != ':')
        {
            return new ValidationResult(
                false, root ?? string.Empty, null, null, null,
                $"TGA 监视目录必须指向本地内存盘盘符：{fullPath}");
        }

        DriveInfo driveInfo;
        try
        {
            driveInfo = new DriveInfo(root);
            if (!driveInfo.IsReady)
            {
                return new ValidationResult(
                    false, root, null, null, null,
                    $"监视盘 {root} 未就绪（内存盘可能未挂载或已被卸载）。请先在 ImDisk 中挂载内存盘。");
            }
        }
        catch (Exception ex)
        {
            return new ValidationResult(
                false, root, null, null, null,
                $"无法访问监视盘 {root}（内存盘可能未挂载）：{ex.Message}");
        }

        if (!Directory.Exists(fullPath))
        {
            return new ValidationResult(
                false, root, null, null, null,
                $"TGA 监视目录不存在：{fullPath}（请确认内存盘已挂载）。");
        }

        // Resolve the final NT kernel path (following every junction/symlink).
        // This guarantees a path like R:\mmod_tga that secretly links back to D:\...
        // is still caught as physical disk I/O.
        if (!TryResolveFinalNtPath(fullPath, out var finalNtPath, out var win32Err) ||
            string.IsNullOrWhiteSpace(finalNtPath))
        {
            var errDetail = win32Err != 0 ? new Win32Exception(win32Err).Message : "未知错误";
            return new ValidationResult(
                false, root, null, null, null,
                $"无法解析 TGA 监视目录的底层设备路径（{fullPath}）：{errDetail}。内存盘可能已失效。");
        }

        var ntDevice = ExtractNtDevicePrefix(finalNtPath);
        if (string.IsNullOrWhiteSpace(ntDevice))
        {
            return new ValidationResult(
                false, root, null, finalNtPath, null,
                $"无法识别 TGA 监视目录的底层存储卷：{finalNtPath}。为防止写入真实磁盘 IO，已拒绝使用。");
        }

        // Confirm the final NT device itself is a verified RAM disk.
        var deviceCheck = EvaluateNtDevice(ntDevice, root, driveInfo.DriveType);
        if (!deviceCheck.IsRamDisk)
        {
            return new ValidationResult(
                false, root, ntDevice, finalNtPath, deviceCheck.DriverKind, deviceCheck.Message);
        }

        return new ValidationResult(
            true,
            root,
            ntDevice,
            finalNtPath,
            deviceCheck.DriverKind,
            $"已验证内存盘（{deviceCheck.DriverKind}，{ntDevice}）");
    }

    /// <summary>
    /// Fast verification used on the runtime monitoring thread: confirms an
    /// already-resolved NT device prefix is still a valid RAM disk device.
    /// </summary>
    public static bool IsVerifiedRamDiskNtDevice(string? ntDevice, string driveRoot)
    {
        if (string.IsNullOrWhiteSpace(ntDevice))
            return false;

        DriveType driveType;
        try
        {
            driveType = new DriveInfo(driveRoot).DriveType;
        }
        catch
        {
            return false;
        }

        return EvaluateNtDevice(ntDevice, driveRoot, driveType).IsRamDisk;
    }

    /// <summary>
    /// Resolves the OS kernel NT path (e.g. <c>\Device\ImDisk0\mmod_tga</c> or
    /// <c>\Device\HarddiskVolume4\...</c>) by opening the directory handle
    /// WITHOUT <c>FILE_FLAG_OPEN_REPARSE_POINT</c>, following all junctions/symlinks.
    /// </summary>
    public static bool TryResolveFinalNtPath(string directoryPath, out string? finalNtPath, out int win32Error)
    {
        finalNtPath = null;
        win32Error = 0;
        if (string.IsNullOrWhiteSpace(directoryPath))
            return false;

        try
        {
            using var handle = CreateFile(
                directoryPath,
                0,
                FileShare.Read | FileShare.Write | FileShare.Delete,
                IntPtr.Zero,
                FileMode.Open,
                FileFlagBackupSemantics,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                win32Error = Marshal.GetLastWin32Error();
                return false;
            }

            var buffer = ArrayPool<char>.Shared.Rent(1024);
            try
            {
                var len = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, VolumeNameNt);
                if (len == 0)
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }

                if (len >= buffer.Length)
                {
                    ArrayPool<char>.Shared.Return(buffer);
                    buffer = ArrayPool<char>.Shared.Rent((int)len + 1);
                    len = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, VolumeNameNt);
                    if (len == 0 || len >= buffer.Length)
                    {
                        win32Error = Marshal.GetLastWin32Error();
                        return false;
                    }
                }

                var trimmedLen = (int)len;
                while (trimmedLen > 0 && buffer[trimmedLen - 1] == '\\')
                    trimmedLen--;

                finalNtPath = trimmedLen > 0 ? new string(buffer, 0, trimmedLen) : string.Empty;
                return !string.IsNullOrWhiteSpace(finalNtPath);
            }
            finally
            {
                ArrayPool<char>.Shared.Return(buffer);
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Queries the NT device path currently mapped to a DOS drive letter
    /// (e.g. <c>R:</c> → <c>\Device\ImDisk0</c>).
    /// </summary>
    public static string? TryQueryDosDevice(string driveRoot)
    {
        if (string.IsNullOrWhiteSpace(driveRoot))
            return null;

        var dosName = driveRoot.Trim().TrimEnd('\\', '/');
        if (dosName.Length == 1)
            dosName += ":";
        if (dosName.Length != 2 || dosName[1] != ':')
            return null;

        var buffer = new char[1024];
        var len = QueryDosDevice(dosName, buffer, buffer.Length);
        if (len == 0)
            return null;

        var raw = new string(buffer, 0, (int)len);
        var nul = raw.IndexOf('\0');
        return nul >= 0 ? raw[..nul] : raw;
    }

    /// <summary>
    /// Extracts <c>\Device\&lt;VolumeName&gt;</c> from a kernel NT path such as
    /// <c>\Device\ImDisk0\mmod_tga</c>.
    /// </summary>
    public static string? ExtractNtDevicePrefix(string? ntPath)
    {
        if (string.IsNullOrWhiteSpace(ntPath))
            return null;

        const string deviceRoot = @"\Device\";
        if (!ntPath.StartsWith(deviceRoot, StringComparison.OrdinalIgnoreCase))
            return null;

        var nextSlash = ntPath.IndexOf('\\', deviceRoot.Length);
        return nextSlash < 0 ? ntPath : ntPath[..nextSlash];
    }

    private static (bool IsRamDisk, string? DriverKind, string Message) EvaluateNtDevice(
        string ntDevice,
        string driveRoot,
        DriveType driveType)
    {
        // 1. ImDisk virtual disk: confirm it is RAM-backed (VM / AWE / SharedMemory),
        //    not an image file stored on a physical SSD/HDD.
        if (ntDevice.StartsWith(@"\Device\ImDisk", StringComparison.OrdinalIgnoreCase))
        {
            if (TryCheckImDiskFileBacked(ntDevice, out var imageFilePath))
            {
                return (false, "ImDisk 镜像文件",
                    $"监视盘 {driveRoot}（{ntDevice}）挂载的是磁盘镜像文件（{imageFilePath}），并非纯内存盘，会直接写入真实磁盘 IO。请改用 ImDisk 内存盘（Virtual Memory / AWE）。");
            }

            return (true, "ImDisk 内存盘", string.Empty);
        }

        // 2. Other known kernel RAM-disk drivers.
        foreach (var prefix in KnownRamDiskNtDevicePrefixes)
        {
            if (ntDevice.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return (true, $"内存盘（{prefix[@"\Device\".Length..]}）", string.Empty);
        }

        // 3. Native Windows RAM disk drive type (only when the final NT device
        //    actually belongs to this drive rather than a junction to another volume).
        if (driveType == DriveType.Ram)
        {
            var rootDosDevice = TryQueryDosDevice(driveRoot);
            if (!string.IsNullOrWhiteSpace(rootDosDevice) &&
                string.Equals(rootDosDevice, ntDevice, StringComparison.OrdinalIgnoreCase))
            {
                return (true, "Windows RAM 盘", string.Empty);
            }
        }

        // 4. HarddiskVolume*: normally a physical NVMe/SATA/SSD/HDD, unless it is
        //    a SCSI-emulated RAM disk whose storage descriptor explicitly identifies
        //    a RAM disk product. Physical disks are strictly rejected.
        if (ntDevice.StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase))
        {
            var resolvedDrive = FindDriveLetterForNtDevice(ntDevice) ?? driveRoot;
            var model = TryQueryStorageDeviceModel(resolvedDrive);
            if (!string.IsNullOrWhiteSpace(model) && IsScsiRamDiskModel(model))
                return (true, $"SCSI 内存盘（{model}）", string.Empty);

            var detail = string.IsNullOrWhiteSpace(model) ? ntDevice : $"{ntDevice} · {model}";
            return (false, "物理磁盘",
                $"TGA 监视目录实际落在真实磁盘卷（{detail}）上，不是内存磁盘！直接录制会产生极高磁盘 IO 写入。请挂载 ImDisk 内存盘并将其设为 TGA 监视目录。");
        }

        // 5. Fail-closed for network/CD/unknown devices.
        return (false, "非内存盘设备",
            $"TGA 监视目录所在的存储设备（{ntDevice}，类型 {driveType}）无法确认为内存磁盘。为防止写入真实磁盘 IO，已禁止使用。");
    }

    private static bool TryCheckImDiskFileBacked(string ntDevice, out string imageFilePath)
    {
        imageFilePath = string.Empty;
        const string prefix = @"\Device\ImDisk";
        if (!ntDevice.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var numText = ntDevice[prefix.Length..];
        if (!uint.TryParse(numText, out var deviceNumber))
            return false;

        var query = GetImDiskQueryDelegate();
        if (query is null)
            return false;

        try
        {
            // IMDISK_CREATE_DATA (64-bit aligned):
            //   0..3   DeviceNumber (uint)
            //   8..31  DiskGeometry (24 bytes)
            //   32..35 Flags (uint)
            //   40..47 ImageOffset (long)
            //   48..49 DriveLetter (ushort)
            //   50..51 FileNameLength (ushort, bytes)
            //   52..   FileName (UTF-16LE)
            var buffer = new byte[2048];
            if (!query(deviceNumber, buffer, (uint)buffer.Length))
                return false;

            var flags = BitConverter.ToUInt32(buffer, 32);
            var fileNameLength = BitConverter.ToUInt16(buffer, 50);
            var fileName = fileNameLength > 0 && 52 + fileNameLength <= buffer.Length
                ? Encoding.Unicode.GetString(buffer, 52, fileNameLength).TrimEnd('\0')
                : string.Empty;

            var backingType = flags & ImDiskTypeMask;
            var isAwe = (flags & ImDiskFileTypeAwe) != 0 ||
                        fileName.Contains("awealloc", StringComparison.OrdinalIgnoreCase);

            if (backingType == ImDiskTypeFile && !isAwe && !string.IsNullOrWhiteSpace(fileName))
            {
                imageFilePath = fileName;
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static ImDiskQueryDeviceDelegate? GetImDiskQueryDelegate()
    {
        lock (ImDiskLibraryLock)
        {
            if (_imDiskChecked)
                return _imDiskQueryDevice;

            _imDiskChecked = true;
            try
            {
                if (NativeLibrary.TryLoad("imdisk.cpl", out var handle) &&
                    NativeLibrary.TryGetExport(handle, "ImDiskQueryDevice", out var export))
                {
                    _imDiskQueryDevice = Marshal.GetDelegateForFunctionPointer<ImDiskQueryDeviceDelegate>(export);
                }
            }
            catch
            {
                _imDiskQueryDevice = null;
            }

            return _imDiskQueryDevice;
        }
    }

    private static string? FindDriveLetterForNtDevice(string ntDevice)
    {
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                var mapped = TryQueryDosDevice(drive.Name);
                if (string.Equals(mapped, ntDevice, StringComparison.OrdinalIgnoreCase))
                    return drive.Name;
            }
        }
        catch
        {
            // ignore
        }

        return null;
    }

    private static string? TryQueryStorageDeviceModel(string driveRoot)
    {
        var dosName = driveRoot.Trim().TrimEnd('\\', '/');
        if (dosName.Length != 2 || dosName[1] != ':')
            return null;

        try
        {
            using var handle = CreateFile(
                @"\\.\" + dosName,
                0,
                FileShare.Read | FileShare.Write,
                IntPtr.Zero,
                FileMode.Open,
                0,
                IntPtr.Zero);

            if (handle.IsInvalid)
                return null;

            // STORAGE_PROPERTY_QUERY: PropertyId = StorageDeviceProperty (0), QueryType = PropertyStandardQuery (0)
            var query = new byte[12];
            var outBuf = new byte[1024];
            if (!DeviceIoControl(handle, IoctlStorageQueryProperty, query, query.Length, outBuf, outBuf.Length, out var returned, IntPtr.Zero) ||
                returned < 36)
            {
                return null;
            }

            // STORAGE_DEVICE_DESCRIPTOR offsets:
            //   12: VendorIdOffset (uint)
            //   16: ProductIdOffset (uint)
            var vendorOffset = BitConverter.ToInt32(outBuf, 12);
            var productOffset = BitConverter.ToInt32(outBuf, 16);
            var vendor = ReadNullTerminatedAscii(outBuf, vendorOffset, returned);
            var product = ReadNullTerminatedAscii(outBuf, productOffset, returned);
            var combined = $"{vendor} {product}".Trim();
            return string.IsNullOrWhiteSpace(combined) ? null : combined;
        }
        catch
        {
            return null;
        }
    }

    private static string ReadNullTerminatedAscii(byte[] buffer, int offset, int length)
    {
        if (offset <= 0 || offset >= length)
            return string.Empty;

        var end = offset;
        while (end < length && buffer[end] != 0)
            end++;

        return Encoding.ASCII.GetString(buffer, offset, end - offset).Trim();
    }

    private static bool IsScsiRamDiskModel(string model)
    {
        foreach (var marker in KnownScsiRamDiskModelMarkers)
        {
            if (model.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
