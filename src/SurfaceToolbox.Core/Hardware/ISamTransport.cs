using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace SurfaceToolbox.Core.Hardware
{
    /// <summary>The sub-command of an SMF channel query (IOCTL_SMF_CHANNEL_ACTION, action 0 = read).</summary>
    public enum SmfSubCommand
    {
        /// <summary>Reads the channel's current value.</summary>
        DataGet = 0,

        /// <summary>Reads whether the channel's data source is online.</summary>
        OnlineStatusGet = 1,

        /// <summary>Reads whether the channel's domain exists on this device (1 = exists).</summary>
        DomainExistGet = 2,

        /// <summary>Reads whether the channel has been configured.</summary>
        ConfiguredGet = 3
    }

    /// <summary>
    /// Carries raw requests to the Surface Serial Hub (SAM) and to SMF Core. The Win32
    /// implementation talks to the drivers; tests supply their own to record the exact bytes
    /// sent and to stand in for hardware the test machine does not have.
    /// </summary>
    public interface ISamTransport : IDisposable
    {
        /// <summary>True when the SAM (Surface Serial Hub) can be reached. May try to (re)open it.</summary>
        bool IsSshAvailable { get; }

        /// <summary>True when SMF Core can be reached. May try to (re)open it.</summary>
        bool IsSmfAvailable { get; }

        /// <summary>
        /// Sends one SAM request frame. <paramref name="response"/> is null for a command that has
        /// no response. Returns false when the SAM cannot be reached or the request failed.
        /// </summary>
        bool SshRequest(byte[] request, byte[]? response, out uint bytesReturned);

        /// <summary>Sends one SMF channel query (40-byte frame). Returns false when SMF cannot be reached or the query failed.</summary>
        bool SmfRequest(byte[] request, byte[] response, out uint bytesReturned);
    }

    /// <summary>
    /// The SAM fan request frames (target category 0x05) and the SMF channel query frame.
    /// Frame layout: TC, TID, IID, HasResponse, CID, PayloadLen (u16 LE), payload.
    /// </summary>
    public static class SamFanFrames
    {
        private const byte TargetCategoryFan = 0x05;
        private const byte TargetId = 0x01;

        /// <summary>CID 0x01: reads the fan's tachometer RPM (u16 response).</summary>
        public static byte[] ReadRpm(byte fanInstance = 1)
            => new byte[] { TargetCategoryFan, TargetId, fanInstance, 0x01, 0x01, 0x00, 0x00 };

        /// <summary>CID 0x03: reads how many fans the SAM drives (u8 response).</summary>
        public static byte[] GetFanCount(byte fanInstance = 1)
            => new byte[] { TargetCategoryFan, TargetId, fanInstance, 0x01, 0x03, 0x00, 0x00 };

        /// <summary>CID 0x06: reads the fan's calibration block (RPM limits and acoustic curve).</summary>
        public static byte[] ReadCalibration(byte fanInstance = 1)
            => new byte[] { TargetCategoryFan, TargetId, fanInstance, 0x01, 0x06, 0x00, 0x00 };

        /// <summary>CID 0x0B: sets the minimum RPM floor; 0 clears it.</summary>
        public static byte[] SetMinRpm(byte fanInstance, ushort rpm)
            => new byte[] { TargetCategoryFan, TargetId, fanInstance, 0x00, 0x0B, 0x02, 0x00, (byte)(rpm & 0xFF), (byte)((rpm >> 8) & 0xFF) };

        /// <summary>CID 0x0C: sets the acoustic ceiling in dB(A) SPL (float32 LE); 0 clears it.</summary>
        public static byte[] SetMaxSpl(byte fanInstance, float maxSpl)
        {
            byte[] frame = { TargetCategoryFan, TargetId, fanInstance, 0x00, 0x0C, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00 };
            BinaryPrimitives.WriteSingleLittleEndian(frame.AsSpan(7, 4), maxSpl);
            return frame;
        }

        /// <summary>CID 0x0E: selects the fan profile.</summary>
        public static byte[] SetFanProfile(byte fanInstance, byte profile)
            => new byte[] { TargetCategoryFan, TargetId, fanInstance, 0x00, 0x0E, 0x01, 0x00, profile };

        /// <summary>CID 0x15: sets the acoustic ceiling in sones (u8); 0 clears it.</summary>
        public static byte[] SetMaxSones(byte fanInstance, byte maxSones)
            => new byte[] { TargetCategoryFan, TargetId, fanInstance, 0x00, 0x15, 0x01, 0x00, maxSones };

        /// <summary>
        /// An SMF channel query: interface GUID (16 bytes), channel id (u32), action command
        /// (u32, 0 = read), sub-command (i32), then 12 zero bytes.
        /// </summary>
        public static byte[] SmfQuery(Guid interfaceGuid, uint channelId, SmfSubCommand subCommand = SmfSubCommand.DataGet)
        {
            byte[] frame = new byte[40];
            Buffer.BlockCopy(interfaceGuid.ToByteArray(), 0, frame, 0, 16);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(16, 4), channelId);
            // Action command 0 (read) stays zero at [20..23].
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(24, 4), (int)subCommand);
            return frame;
        }
    }

    /// <summary>
    /// Talks to the Surface Serial Hub and SMF Core drivers with DeviceIoControl. A handle that
    /// goes stale (device removed, resumed from sleep) is reopened once and the request retried;
    /// reopening is throttled so an absent device is not searched for on every request.
    /// </summary>
    internal sealed class Win32SamTransport : ISamTransport
    {
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;

        private const uint IOCTL_SSH_SEND_COMMAND_TO_TARGET = 0x04001C48;
        private const uint IOCTL_SMF_CHANNEL_ACTION = 0x1FAA000C;

        private const string FallbackSshPath = @"\\?\ACPI#MSHW0084#2&daba3ff&0#{99bbc337-05d6-4819-b648-39589febb93e}";
        private const string FallbackSmfPath = @"\\?\{16C280BF-D438-43C1-BBF3-688CA0D43E2F}#SurfaceSystemManagementFramework#3&1e75d51e&0&SID_DEVICE_01#{b98aea2e-7ee8-403c-8232-f0d48d5dd338}";

        // Several Surface drivers share the SMF Core interface GUID, so only the SMF one is accepted.
        private const string SmfDeviceMarker = "SurfaceSystemManagementFramework";
        private const string SshDeviceMarker = "MSHW0084";

        private const long HandleRetryIntervalMs = 5000;

        // Win32 error codes indicating an open device handle is no longer valid and must be reopened.
        private const int ERROR_FILE_NOT_FOUND = 2;
        private const int ERROR_INVALID_HANDLE = 6;
        private const int ERROR_DEVICE_NOT_CONNECTED = 1167;
        private const int ERROR_DEVICE_REMOVED = 1617;

        private readonly object _sshLock = new();
        private readonly object _smfLock = new();
        private IntPtr _sshHandle = IntPtr.Zero;
        private IntPtr _smfHandle = IntPtr.Zero;
        private long _lastSshOpenAttemptMs;
        private long _lastSmfOpenAttemptMs;
        private bool _disposed;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            IntPtr hDevice,
            uint dwIoControlCode,
            byte[] lpInBuffer,
            uint nInBufferSize,
            [Out] byte[]? lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        public Win32SamTransport()
        {
            // Opened eagerly (SMF first), as SurfaceSamClient always has.
            lock (_smfLock) { EnsureSmfHandle(); }
            lock (_sshLock) { EnsureSshHandle(); }
        }

        public bool IsSshAvailable
        {
            get
            {
                lock (_sshLock)
                {
                    return EnsureSshHandle();
                }
            }
        }

        public bool IsSmfAvailable
        {
            get
            {
                lock (_smfLock)
                {
                    return EnsureSmfHandle();
                }
            }
        }

        public bool SshRequest(byte[] request, byte[]? response, out uint bytesReturned)
        {
            ArgumentNullException.ThrowIfNull(request);
            lock (_sshLock)
            {
                bytesReturned = 0;
                if (!EnsureSshHandle())
                    return false;

                return InvokeSshIoctl(request, response, out bytesReturned);
            }
        }

        public bool SmfRequest(byte[] request, byte[] response, out uint bytesReturned)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(response);
            lock (_smfLock)
            {
                bytesReturned = 0;
                if (!EnsureSmfHandle())
                    return false;

                return InvokeSmfIoctl(request, response, out bytesReturned);
            }
        }

        // Stale-handle retry reopens immediately, ignoring the 5-second absent-device throttle.
        private bool InvokeSshIoctl(byte[] inBuf, byte[]? outBuf, out uint bytesRet)
        {
            uint outLen = outBuf != null ? (uint)outBuf.Length : 0;
            if (DeviceIoControl(_sshHandle, IOCTL_SSH_SEND_COMMAND_TO_TARGET, inBuf, (uint)inBuf.Length, outBuf, outLen, out bytesRet, IntPtr.Zero))
                return true;

            if (IsStaleHandleError(Marshal.GetLastWin32Error()))
            {
                ResetHandle(ref _sshHandle);
                _lastSshOpenAttemptMs = 0;
                if (EnsureSshHandle())
                {
                    return DeviceIoControl(_sshHandle, IOCTL_SSH_SEND_COMMAND_TO_TARGET, inBuf, (uint)inBuf.Length, outBuf, outLen, out bytesRet, IntPtr.Zero);
                }
            }

            return false;
        }

        private bool InvokeSmfIoctl(byte[] inBuf, byte[] outBuf, out uint bytesRet)
        {
            if (DeviceIoControl(_smfHandle, IOCTL_SMF_CHANNEL_ACTION, inBuf, (uint)inBuf.Length, outBuf, (uint)outBuf.Length, out bytesRet, IntPtr.Zero))
                return true;

            if (IsStaleHandleError(Marshal.GetLastWin32Error()))
            {
                ResetHandle(ref _smfHandle);
                _lastSmfOpenAttemptMs = 0;
                if (EnsureSmfHandle())
                {
                    return DeviceIoControl(_smfHandle, IOCTL_SMF_CHANNEL_ACTION, inBuf, (uint)inBuf.Length, outBuf, (uint)outBuf.Length, out bytesRet, IntPtr.Zero);
                }
            }

            return false;
        }

        private static bool IsStaleHandleError(int err) =>
            err == ERROR_INVALID_HANDLE ||
            err == ERROR_FILE_NOT_FOUND ||
            err == ERROR_DEVICE_NOT_CONNECTED ||
            err == ERROR_DEVICE_REMOVED;

        private static void ResetHandle(ref IntPtr handle)
        {
            if (IsValidHandle(handle))
            {
                try { CloseHandle(handle); } catch { }
            }
            handle = IntPtr.Zero;
        }

        private bool EnsureSshHandle()
        {
            if (_disposed)
                return false;

            if (IsValidHandle(_sshHandle))
                return true;

            long now = Environment.TickCount64;
            if (_lastSshOpenAttemptMs != 0 && now - _lastSshOpenAttemptMs < HandleRetryIntervalMs)
                return false;
            _lastSshOpenAttemptMs = now;

            string? resolved = ResolveSshPath();
            if (resolved != null)
            {
                _sshHandle = OpenDevice(resolved);
                if (IsValidHandle(_sshHandle))
                    return true;
            }

            _sshHandle = OpenDevice(FallbackSshPath);
            return IsValidHandle(_sshHandle);
        }

        private bool EnsureSmfHandle()
        {
            if (_disposed)
                return false;

            if (IsValidHandle(_smfHandle))
                return true;

            long now = Environment.TickCount64;
            if (_lastSmfOpenAttemptMs != 0 && now - _lastSmfOpenAttemptMs < HandleRetryIntervalMs)
                return false;
            _lastSmfOpenAttemptMs = now;

            string? resolved = ResolveSmfPath();
            if (resolved != null)
            {
                _smfHandle = OpenDevice(resolved);
                if (IsValidHandle(_smfHandle))
                    return true;
            }

            _smfHandle = OpenDevice(FallbackSmfPath);
            return IsValidHandle(_smfHandle);
        }

        // The Surface Pro 9's hub is MSHW0084; other models expose the same interface class under
        // another hardware id, so any present hub is the next choice.
        private static string? ResolveSshPath()
        {
            string[] entries = DeviceInterfaceEnumerator.GetPresentInterfaces(SurfaceSamClient.GUID_DEVINTERFACE_SURFACE_SERIAL_HUB);
            foreach (string entry in entries)
            {
                if (entry.Contains(SshDeviceMarker, StringComparison.OrdinalIgnoreCase))
                    return entry;
            }

            return entries.Length > 0 ? entries[0] : null;
        }

        // No first-entry fallback here: other Surface drivers register the same interface class.
        private static string? ResolveSmfPath()
        {
            foreach (string entry in DeviceInterfaceEnumerator.GetPresentInterfaces(SurfaceSamClient.GUID_DEVINTERFACE_SMF_CORE))
            {
                if (entry.Contains(SmfDeviceMarker, StringComparison.OrdinalIgnoreCase))
                    return entry;
            }

            return null;
        }

        private static IntPtr OpenDevice(string path)
        {
            return CreateFileW(
                path,
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                0,
                IntPtr.Zero);
        }

        private static bool IsValidHandle(IntPtr handle)
        {
            return handle != IntPtr.Zero && handle != new IntPtr(-1);
        }

        public void Dispose()
        {
            lock (_sshLock)
            {
                lock (_smfLock)
                {
                    if (_disposed) return;
                    _disposed = true;

                    if (IsValidHandle(_sshHandle))
                    {
                        CloseHandle(_sshHandle);
                        _sshHandle = IntPtr.Zero;
                    }

                    if (IsValidHandle(_smfHandle))
                    {
                        CloseHandle(_smfHandle);
                        _smfHandle = IntPtr.Zero;
                    }
                }
            }
        }
    }
}
