using System;
using System.Runtime.InteropServices;

namespace SurfaceToolbox.Core.Hardware
{
    /// <summary>
    /// Lists the present device interfaces of one interface class through CfgMgr32. Shared by the
    /// SAM transport, the battery reader and device detection so the P/Invokes live in one place.
    /// </summary>
    internal static class DeviceInterfaceEnumerator
    {
        private const uint CM_GET_DEVICE_INTERFACE_LIST_PRESENT = 0x00000000;
        private const uint CR_SUCCESS = 0x00000000;
        private const uint CR_BUFFER_SMALL = 0x0000001A;

        // The list can grow between the size query and the list query (a device arriving), which
        // CfgMgr32 reports as CR_BUFFER_SMALL; the size is asked for again a few times.
        private const int MaxAttempts = 3;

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

        /// <summary>
        /// The symbolic link paths of every present interface of <paramref name="interfaceGuid"/>,
        /// sorted ordinally (case-insensitive) so the order is stable between calls. Empty when
        /// there are none or the list cannot be read.
        /// </summary>
        internal static string[] GetPresentInterfaces(Guid interfaceGuid)
        {
            try
            {
                Guid guid = interfaceGuid;
                for (int attempt = 0; attempt < MaxAttempts; attempt++)
                {
                    if (CM_Get_Device_Interface_List_SizeW(out uint length, ref guid, null, CM_GET_DEVICE_INTERFACE_LIST_PRESENT) != CR_SUCCESS || length <= 1)
                        return Array.Empty<string>();

                    char[] buffer = new char[length];
                    uint result = CM_Get_Device_Interface_ListW(ref guid, null, buffer, length, CM_GET_DEVICE_INTERFACE_LIST_PRESENT);
                    if (result == CR_BUFFER_SMALL)
                        continue;
                    if (result != CR_SUCCESS)
                        return Array.Empty<string>();

                    string[] entries = new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                    Array.Sort(entries, StringComparer.OrdinalIgnoreCase);
                    return entries;
                }
            }
            catch
            {
                // CfgMgr32 unavailable or the call failed: treat as no interfaces.
            }

            return Array.Empty<string>();
        }
    }
}
