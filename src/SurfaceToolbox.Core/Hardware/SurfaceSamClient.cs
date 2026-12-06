using System;
using System.Runtime.InteropServices;

namespace SurfaceToolbox.Core.Hardware
{
    public sealed class SurfaceSamClient : IDisposable
    {
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;

        private const uint IOCTL_SSH_SEND_COMMAND_TO_TARGET = 0x04001C48;
        private const uint IOCTL_SMF_CHANNEL_ACTION = 0x1FAA000C;
        private const uint CM_GET_DEVICE_INTERFACE_LIST_PRESENT = 0x00000000;
        private const uint CR_SUCCESS = 0x00000000;

        public const ushort MinManualFanRpm = 2200;
        public const ushort MaxManualFanRpm = 6000;

        public static readonly Guid GUID_DEVINTERFACE_SURFACE_SERIAL_HUB = new("99bbc337-05d6-4819-b648-39589febb93e");
        public static readonly Guid GUID_DEVINTERFACE_SMF_CORE           = new("b98aea2e-7ee8-403c-8232-f0d48d5dd338");

        public static readonly Guid GUID_SMF_FAN_INTERFACE   = new("b620798f-6fb0-42ef-b9b3-d2370402e089");
        public static readonly Guid GUID_SMF_POWER_LIMITS    = new("fb805e77-616e-4ea8-bac1-6859a6c2d4b1");
        public static readonly Guid GUID_SMF_PROCESSOR_POWER = new("049e36f2-906d-47f2-aca4-610552bfb1fa");
        public static readonly Guid GUID_SMF_SYSTEM_SLIDER   = new("2dd6960f-1a04-4d04-b894-2b740387143b");

        private const string FallbackSshPath = @"\\?\ACPI#MSHW0084#2&daba3ff&0#{99bbc337-05d6-4819-b648-39589febb93e}";
        private const string FallbackSmfPath = @"\\?\{16C280BF-D438-43C1-BBF3-688CA0D43E2F}#SurfaceSystemManagementFramework#3&1e75d51e&0&SID_DEVICE_01#{b98aea2e-7ee8-403c-8232-f0d48d5dd338}";

        private const long HandleRetryIntervalMs = 5000;

        // Win32 error codes indicating an open device handle is no longer valid and must be reopened.
        private const int ERROR_FILE_NOT_FOUND = 2;
        private const int ERROR_INVALID_HANDLE = 6;
        private const int ERROR_DEVICE_NOT_CONNECTED = 1167;
        private const int ERROR_DEVICE_REMOVED = 1617;

        private readonly object _syncRoot = new();
        private readonly System.Collections.Generic.Dictionary<byte, (float Slope, float Intercept)> _calibrationCache = new();
        private readonly System.Collections.Generic.HashSet<byte> _activeCeilings = new();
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

        [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_Interface_List_SizeW(
            out uint pulLen,
            ref Guid InterfaceClassGuid,
            string? pDeviceID,
            uint ulFlags);

        [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_Interface_ListW(
            ref Guid InterfaceClassGuid,
            string? pDeviceID,
            [Out] char[] Buffer,
            uint BufferLen,
            uint ulFlags);

        public SurfaceSamClient()
        {
            EnsureSmfHandle();
            EnsureSshHandle();
        }

        public bool IsDirectSamAvailable
        {
            get
            {
                lock (_syncRoot)
                {
                    return EnsureSshHandle();
                }
            }
        }

        public bool IsSmfTelemetryAvailable
        {
            get
            {
                lock (_syncRoot)
                {
                    return EnsureSmfHandle();
                }
            }
        }

        public bool TryReadFanRpm(out int rpm, byte fanInstance = 1)
            => TryReadFanRpm(out rpm, out _, fanInstance);

        public bool TryReadFanRpm(out int rpm, out bool isDirectSam, byte fanInstance = 1)
        {
            rpm = 0;
            isDirectSam = false;
            lock (_syncRoot)
            {
                if (EnsureSshHandle())
                {
                    // TC=0x05 (Fan), TID=0x01, IID=fanInstance, HasResponse=0x01, CID=0x01, PayloadLen=0x0000
                    byte[] inBuf = { 0x05, 0x01, fanInstance, 0x01, 0x01, 0x00, 0x00 };
                    byte[] outBuf = new byte[2];
                    if (InvokeSshIoctl(inBuf, outBuf, out uint bytesRet) && bytesRet >= 2)
                    {
                        rpm = BitConverter.ToUInt16(outBuf, 0);
                        isDirectSam = true;
                        return true;
                    }
                }
            }

            // Fallback to SMF Core target RPM channel (0x65) when running unprivileged
            if (TryReadSmfChannel(GUID_SMF_FAN_INTERFACE, 0x65, out long smfRpm) && smfRpm >= 0)
            {
                rpm = (int)smfRpm;
                return true;
            }

            return false;
        }

        public bool TrySetFanRpm(ushort targetRpm, byte fanInstance = 1)
        {
            ushort effectiveRpm = targetRpm == 0
                ? (ushort)0
                : Math.Clamp(targetRpm, MinManualFanRpm, MaxManualFanRpm);

            lock (_syncRoot)
            {
                if (!EnsureSshHandle())
                    return false;

                byte lo = (byte)(effectiveRpm & 0xFF);
                byte hi = (byte)((effectiveRpm >> 8) & 0xFF);
                // TC=0x05 (Fan), TID=0x01, IID=fanInstance, HasResponse=0x00, CID=0x0B (SetMinFanRpm), PayloadLen=0x0002
                byte[] inBuf = { 0x05, 0x01, fanInstance, 0x00, 0x0B, 0x02, 0x00, lo, hi };
                return InvokeSshIoctl(inBuf, null, out _);
            }
        }

        /// <summary>
        /// Sets the SAM acoustic ceiling in dB(A) SPL (CID=0x0C). Pass 0 to clear the ceiling and
        /// return to firmware defaults.
        /// </summary>
        public bool TrySetMaxFanSpl(float maxSpl, byte fanInstance = 1)
        {
            lock (_syncRoot)
            {
                if (!EnsureSshHandle())
                    return false;

                byte[] splBytes = BitConverter.GetBytes(maxSpl);
                // TC=0x05 (Fan), TID=0x01, IID=fanInstance, HasResponse=0x00, CID=0x0C (SetMaxFanSpl), PayloadLen=0x0004
                byte[] inBuf = { 0x05, 0x01, fanInstance, 0x00, 0x0C, 0x04, 0x00, splBytes[0], splBytes[1], splBytes[2], splBytes[3] };
                bool ok = InvokeSshIoctl(inBuf, null, out _);
                if (ok)
                {
                    if (maxSpl > 0.0f)
                        _activeCeilings.Add(fanInstance);
                    else
                        _activeCeilings.Remove(fanInstance);
                }
                return ok;
            }
        }

        /// <summary>
        /// Reads the SAM fan SPL-to-RPM linear calibration (CID=0x06): RPM = slope * SPL + intercept.
        /// </summary>
        public bool TryReadFanCalibration(out float splSlope, out float splIntercept, byte fanInstance = 1)
        {
            lock (_syncRoot)
            {
                if (_calibrationCache.TryGetValue(fanInstance, out var cached))
                {
                    splSlope = cached.Slope;
                    splIntercept = cached.Intercept;
                    return cached.Slope > 1.0f;
                }

                splSlope = 0;
                splIntercept = 0;
                if (!EnsureSshHandle())
                    return false;

                // TC=0x05 (Fan), TID=0x01, IID=fanInstance, HasResponse=0x01, CID=0x06, PayloadLen=0x0000
                byte[] inBuf = { 0x05, 0x01, fanInstance, 0x01, 0x06, 0x00, 0x00 };
                byte[] outBuf = new byte[26];
                if (InvokeSshIoctl(inBuf, outBuf, out uint bytesRet) && bytesRet >= 22)
                {
                    float slope = BitConverter.ToSingle(outBuf, 14);
                    float intercept = BitConverter.ToSingle(outBuf, 18);
                    if (!float.IsNaN(slope) && !float.IsInfinity(slope) && slope > 1.0f &&
                        !float.IsNaN(intercept) && !float.IsInfinity(intercept))
                    {
                        _calibrationCache[fanInstance] = (slope, intercept);
                        splSlope = slope;
                        splIntercept = intercept;
                        return true;
                    }
                }

                return false;
            }
        }

        /// <summary>
        /// Drives both the minimum RPM floor (CID=0x0B) and the maximum SPL ceiling (CID=0x0C) so
        /// the fan can be controlled both up and down, including when plugged in and charging.
        /// Passing 0 clears both overrides. When <paramref name="applyCeiling"/> is false, the
        /// acoustic ceiling is cleared (0.0f) while keeping the RPM floor active.
        /// </summary>
        public bool TrySetFanTargetRpm(ushort targetRpm, byte fanInstance = 1, bool applyCeiling = true)
        {
            if (targetRpm == 0)
            {
                bool hadCeiling;
                lock (_syncRoot) { hadCeiling = _activeCeilings.Contains(fanInstance); }

                bool floorCleared = TrySetFanRpm(0, fanInstance);
                bool ceilingCleared = TrySetMaxFanSpl(0.0f, fanInstance);
                return floorCleared && (ceilingCleared || !hadCeiling);
            }

            ushort effectiveRpm = Math.Clamp(targetRpm, MinManualFanRpm, MaxManualFanRpm);
            bool floorSet = TrySetFanRpm(effectiveRpm, fanInstance);

            if (!applyCeiling)
            {
                bool hadCeiling;
                lock (_syncRoot) { hadCeiling = _activeCeilings.Contains(fanInstance); }
                bool ceilingCleared = TrySetMaxFanSpl(0.0f, fanInstance);
                return floorSet && (ceilingCleared || !hadCeiling);
            }

            if (TryReadFanCalibration(out float slope, out float intercept, fanInstance))
            {
                float computedSpl = (effectiveRpm - intercept) / slope;
                if (computedSpl > 45.0f)
                {
                    // Do not clamp the ceiling below the requested floor; clear the ceiling instead.
                    bool ceilingCleared = TrySetMaxFanSpl(0.0f, fanInstance);
                    return floorSet && ceilingCleared;
                }

                float targetSpl = Math.Max(computedSpl, 14.0f);
                bool ceilingSet = TrySetMaxFanSpl(targetSpl, fanInstance);
                return floorSet && ceilingSet;
            }

            return floorSet;
        }

        public bool TrySetFanProfile(byte profile, byte fanInstance = 1)
        {
            lock (_syncRoot)
            {
                if (!EnsureSshHandle())
                    return false;

                // TC=0x05 (Fan), TID=0x01, IID=fanInstance, HasResponse=0x00, CID=0x0E, PayloadLen=0x0001
                byte[] inBuf = { 0x05, 0x01, fanInstance, 0x00, 0x0E, 0x01, 0x00, profile };
                return InvokeSshIoctl(inBuf, null, out _);
            }
        }

        public bool TryReadSmfFanProfile(out int profile)
        {
            profile = 2;
            if (TryReadSmfChannel(GUID_SMF_FAN_INTERFACE, 0xC9, out long val))
            {
                profile = (int)val;
                return true;
            }
            return false;
        }

        public bool TryReadPowerLimits(out double pl1Watts, out double pl2Watts)
        {
            pl1Watts = 0;
            pl2Watts = 0;
            bool ok1 = TryReadSmfChannel(GUID_SMF_POWER_LIMITS, 0x01, out long rawCh1Mw);
            bool ok2 = TryReadSmfChannel(GUID_SMF_POWER_LIMITS, 0x02, out long rawCh2Mw);
            double w1 = (ok1 && rawCh1Mw > 0) ? Math.Round(rawCh1Mw / 1000.0, 1) : 0;
            double w2 = (ok2 && rawCh2Mw > 0) ? Math.Round(rawCh2Mw / 1000.0, 1) : 0;

            if (w1 > 0 && w2 > 0)
            {
                pl1Watts = Math.Min(w1, w2);
                pl2Watts = Math.Max(w1, w2);
            }
            else
            {
                // Channel 0x02 is sustained O_CPU_AVG (PL1); channel 0x01 is burst limit (PL2).
                pl1Watts = w2;
                pl2Watts = w1;
            }

            return w1 > 0 || w2 > 0;
        }

        public bool TryReadPackagePower(out double packageWatts)
        {
            packageWatts = 0;
            if (TryReadSmfChannel(GUID_SMF_PROCESSOR_POWER, 0x01, out long rawMw) && rawMw > 0)
            {
                packageWatts = Math.Round(rawMw / 1000.0, 1);
                return true;
            }
            return false;
        }

        public bool TryReadSmfChannel(Guid interfaceGuid, uint channelId, out long value)
        {
            value = 0;
            lock (_syncRoot)
            {
                if (!EnsureSmfHandle())
                    return false;

                byte[] inBuf = new byte[40];
                byte[] guidBytes = interfaceGuid.ToByteArray();
                Buffer.BlockCopy(guidBytes, 0, inBuf, 0, 16);
                BitConverter.GetBytes(channelId).CopyTo(inBuf, 16);
                // cmd = 0 (Read), subcmd = 0 (DataGet) are already 0 in inBuf[20..27]

                byte[] outBuf = new byte[16];
                if (InvokeSmfIoctl(inBuf, outBuf, out uint bytesRet) && bytesRet >= 8)
                {
                    value = BitConverter.ToInt64(outBuf, 0);
                    return true;
                }

                return false;
            }
        }

        private bool InvokeSshIoctl(byte[] inBuf, byte[]? outBuf, out uint bytesRet)
        {
            uint outLen = outBuf != null ? (uint)outBuf.Length : 0;
            if (DeviceIoControl(_sshHandle, IOCTL_SSH_SEND_COMMAND_TO_TARGET, inBuf, (uint)inBuf.Length, outBuf, outLen, out bytesRet, IntPtr.Zero))
                return true;

            if (IsStaleHandleError(Marshal.GetLastWin32Error()))
            {
                ResetHandle(ref _sshHandle);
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

            string? resolved = ResolveDeviceInterfacePath(GUID_DEVINTERFACE_SURFACE_SERIAL_HUB, "MSHW0084");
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

            string? resolved = ResolveDeviceInterfacePath(GUID_DEVINTERFACE_SMF_CORE, "SurfaceSystemManagementFramework");
            if (resolved != null)
            {
                _smfHandle = OpenDevice(resolved);
                if (IsValidHandle(_smfHandle))
                    return true;
            }

            _smfHandle = OpenDevice(FallbackSmfPath);
            return IsValidHandle(_smfHandle);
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

        private static string? ResolveDeviceInterfacePath(Guid interfaceGuid, string requiredSubstring)
        {
            try
            {
                Guid guid = interfaceGuid;
                if (CM_Get_Device_Interface_List_SizeW(out uint len, ref guid, null, CM_GET_DEVICE_INTERFACE_LIST_PRESENT) == CR_SUCCESS && len > 1)
                {
                    char[] buf = new char[len];
                    if (CM_Get_Device_Interface_ListW(ref guid, null, buf, len, CM_GET_DEVICE_INTERFACE_LIST_PRESENT) == CR_SUCCESS)
                    {
                        string multiSz = new string(buf);
                        string[] entries = multiSz.Split('\0', StringSplitOptions.RemoveEmptyEntries);
                        foreach (string entry in entries)
                        {
                            if (entry.Contains(requiredSubstring, StringComparison.OrdinalIgnoreCase))
                            {
                                return entry;
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignore and use fallback path
            }
            return null;
        }

        private static bool IsValidHandle(IntPtr handle)
        {
            return handle != IntPtr.Zero && handle != new IntPtr(-1);
        }

        public void Dispose()
        {
            lock (_syncRoot)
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
