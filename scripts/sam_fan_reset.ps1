<#
.SYNOPSIS
    Clears the fan overrides Surface Toolbox sets through the SAM, on every fan the device has.
.DESCRIPTION
    Dot-source this file, then call:

        $result = [SurfaceSamFanReset]::ClearAllFans($resetProfile)

    It asks the SAM how many fans there are (CID 0x03) and queries SMF (0x6F SPL / 0x72 sones)
    when available, then clears the RPM floor (CID 0x0B = 0) and only the matching ceiling
    (CID 0x0C = 0.0 on SPL/default devices, CID 0x15 = 0 where SMF exposes 0x72). With
    $resetProfile it also sets fan profile 2 (CID 0x0E). A device that reports no fans gets no
    commands at all. When the fan count cannot be read, only fan 1 is tried.

    The result has:
      Status            Cleared  - every fan tried was cleared
                        NoFans   - the SAM reports no fans; nothing was sent
                        Partial  - some fans were cleared, not all
                        Failed   - no fan could be cleared
                        NoDevice - the SAM could not be opened (not a Surface, or not elevated)
      DetectedFanCount  The fan count the SAM reported, or -1 when it could not be read
      FansAttempted     How many fans were sent commands
      FansCleared       How many of them had both their floor and matching ceiling(s) cleared

    Needs administrator rights to open the SAM. Written for C# 5 so that both Windows PowerShell
    5.1 and PowerShell 7 can compile it.
#>

if (-not ("SurfaceSamFanReset" -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public sealed class SurfaceSamFanResetResult
{
    public SurfaceSamFanResetResult(string status, int detectedFanCount, int fansAttempted, int fansCleared)
    {
        Status = status;
        DetectedFanCount = detectedFanCount;
        FansAttempted = fansAttempted;
        FansCleared = fansCleared;
    }

    public string Status { get; private set; }
    public int DetectedFanCount { get; private set; }
    public int FansAttempted { get; private set; }
    public int FansCleared { get; private set; }

    public override string ToString()
    {
        return string.Format("{0} (fans reported: {1}, attempted: {2}, cleared: {3})", Status, DetectedFanCount, FansAttempted, FansCleared);
    }
}

public static class SurfaceSamFanReset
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

    // The same limit the app trusts: a larger fan count is treated as no answer.
    private const int MaxFanInstances = 4;
    private const int FallbackFanCount = 1;

    private static readonly Guid SerialHubInterface = new Guid("99bbc337-05d6-4819-b648-39589febb93e");
    private static readonly Guid SmfCoreInterface = new Guid("b98aea2e-7ee8-403c-8232-f0d48d5dd338");
    private static readonly Guid SmfFanInterface = new Guid("b620798f-6fb0-42ef-b9b3-d2370402e089");

    private const string FallbackSshPath = @"\\?\ACPI#MSHW0084#2&daba3ff&0#{99bbc337-05d6-4819-b648-39589febb93e}";
    private const string FallbackSmfPath = @"\\?\{16C280BF-D438-43C1-BBF3-688CA0D43E2F}#SurfaceSystemManagementFramework#3&1e75d51e&0&SID_DEVICE_01#{b98aea2e-7ee8-403c-8232-f0d48d5dd338}";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, byte[] lpInBuffer, uint nInBufferSize, byte[] lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_Interface_List_SizeW(out uint pulLen, ref Guid InterfaceClassGuid, string pDeviceID, uint ulFlags);

    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_Interface_ListW(ref Guid InterfaceClassGuid, string pDeviceID, [Out] char[] Buffer, uint BufferLen, uint ulFlags);

    public static SurfaceSamFanResetResult ClearAllFans(bool resetProfile)
    {
        IntPtr handle = OpenSerialHub();
        if (!IsValid(handle))
        {
            return new SurfaceSamFanResetResult("NoDevice", -1, 0, 0);
        }

        try
        {
            int detected = ReadFanCount(handle);
            if (detected == 0)
            {
                // A fanless device: nothing to clear, and nothing is sent.
                return new SurfaceSamFanResetResult("NoFans", 0, 0, 0);
            }

            bool sendSpl = true;
            bool sendSones = false;
            IntPtr smfHandle = OpenSmfCore();
            if (IsValid(smfHandle))
            {
                try
                {
                    bool splPresent = IsSmfChannelPresent(smfHandle, SmfFanInterface, 0x6Fu);
                    bool sonesPresent = IsSmfChannelPresent(smfHandle, SmfFanInterface, 0x72u);
                    sendSpl = !(sonesPresent && !splPresent);
                    sendSones = sonesPresent;
                }
                finally
                {
                    CloseHandle(smfHandle);
                }
            }

            int fans = detected > 0 ? detected : FallbackFanCount;
            int cleared = 0;
            for (int instance = 1; instance <= fans; instance++)
            {
                byte iid = (byte)instance;
                bool floorOk = Send(handle, new byte[] { 0x05, 0x01, iid, 0x00, 0x0B, 0x02, 0x00, 0x00, 0x00 });
                bool splOk = !sendSpl || Send(handle, new byte[] { 0x05, 0x01, iid, 0x00, 0x0C, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00 });
                bool sonesOk = !sendSones || Send(handle, new byte[] { 0x05, 0x01, iid, 0x00, 0x15, 0x01, 0x00, 0x00 });
                if (resetProfile)
                {
                    Send(handle, new byte[] { 0x05, 0x01, iid, 0x00, 0x0E, 0x01, 0x00, 0x02 });
                }

                if (floorOk && splOk && sonesOk)
                {
                    cleared++;
                }
            }

            string status = cleared == fans ? "Cleared" : (cleared > 0 ? "Partial" : "Failed");
            return new SurfaceSamFanResetResult(status, detected, fans, cleared);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    // CID 0x03: how many fans the SAM drives. -1 when it does not answer, or answers more than
    // the app trusts.
    private static int ReadFanCount(IntPtr handle)
    {
        byte[] request = new byte[] { 0x05, 0x01, 0x01, 0x01, 0x03, 0x00, 0x00 };
        byte[] response = new byte[8];
        uint bytesReturned;
        if (DeviceIoControl(handle, IOCTL_SSH_SEND_COMMAND_TO_TARGET, request, (uint)request.Length, response, (uint)response.Length, out bytesReturned, IntPtr.Zero) &&
            bytesReturned >= 1 && response[0] <= MaxFanInstances)
        {
            return response[0];
        }

        return -1;
    }

    private static bool IsSmfChannelPresent(IntPtr smfHandle, Guid interfaceGuid, uint channelId)
    {
        long value;
        if (QuerySmfChannel(smfHandle, interfaceGuid, channelId, 0, out value))
        {
            return true;
        }
        if (QuerySmfChannel(smfHandle, interfaceGuid, channelId, 2, out value))
        {
            return value != 0;
        }
        return false;
    }

    private static bool QuerySmfChannel(IntPtr smfHandle, Guid interfaceGuid, uint channelId, int subCommand, out long value)
    {
        value = 0;
        byte[] inBuf = new byte[40];
        Buffer.BlockCopy(interfaceGuid.ToByteArray(), 0, inBuf, 0, 16);
        Buffer.BlockCopy(BitConverter.GetBytes(channelId), 0, inBuf, 16, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(subCommand), 0, inBuf, 24, 4);
        byte[] outBuf = new byte[16];
        uint bytesReturned;
        if (DeviceIoControl(smfHandle, IOCTL_SMF_CHANNEL_ACTION, inBuf, (uint)inBuf.Length, outBuf, (uint)outBuf.Length, out bytesReturned, IntPtr.Zero) &&
            bytesReturned >= 8)
        {
            value = BitConverter.ToInt64(outBuf, 0);
            return true;
        }
        return false;
    }

    private static bool Send(IntPtr handle, byte[] frame)
    {
        uint bytesReturned;
        return DeviceIoControl(handle, IOCTL_SSH_SEND_COMMAND_TO_TARGET, frame, (uint)frame.Length, null, 0, out bytesReturned, IntPtr.Zero);
    }

    // The Surface Pro 9's hub is MSHW0084; another model's hub is the first present interface of
    // the same class; the fixed Surface Pro 9 path is the last resort.
    private static IntPtr OpenSerialHub()
    {
        string resolved = ResolveInterfacePath(SerialHubInterface, "MSHW0084", true);
        if (!string.IsNullOrEmpty(resolved))
        {
            IntPtr handle = Open(resolved);
            if (IsValid(handle))
            {
                return handle;
            }
        }

        return Open(FallbackSshPath);
    }

    // Strictly match SurfaceSystemManagementFramework (several drivers share this GUID).
    private static IntPtr OpenSmfCore()
    {
        string resolved = ResolveInterfacePath(SmfCoreInterface, "SurfaceSystemManagementFramework", false);
        if (!string.IsNullOrEmpty(resolved))
        {
            IntPtr handle = Open(resolved);
            if (IsValid(handle))
            {
                return handle;
            }
        }

        return Open(FallbackSmfPath);
    }

    private static string ResolveInterfacePath(Guid interfaceGuid, string marker, bool allowFirstEntryFallback)
    {
        try
        {
            Guid guid = interfaceGuid;
            uint length;
            if (CM_Get_Device_Interface_List_SizeW(out length, ref guid, null, CM_GET_DEVICE_INTERFACE_LIST_PRESENT) != CR_SUCCESS || length <= 1)
            {
                return null;
            }

            char[] buffer = new char[length];
            if (CM_Get_Device_Interface_ListW(ref guid, null, buffer, length, CM_GET_DEVICE_INTERFACE_LIST_PRESENT) != CR_SUCCESS)
            {
                return null;
            }

            string[] entries = new string(buffer).Split(new char[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
            Array.Sort(entries, StringComparer.OrdinalIgnoreCase);
            foreach (string entry in entries)
            {
                if (entry.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return entry;
                }
            }

            return (allowFirstEntryFallback && entries.Length > 0) ? entries[0] : null;
        }
        catch
        {
            return null;
        }
    }

    private static IntPtr Open(string path)
    {
        return CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
    }

    private static bool IsValid(IntPtr handle)
    {
        return handle != IntPtr.Zero && handle != new IntPtr(-1);
    }
}
"@
}
