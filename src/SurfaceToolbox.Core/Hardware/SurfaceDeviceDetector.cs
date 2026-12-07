using System;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SurfaceToolbox.Core.Hardware
{
    public class SurfaceDeviceInfo
    {
        public string Manufacturer { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public string ProcessorName { get; set; } = string.Empty;
        public bool IsSurfaceDevice { get; set; }
        public bool HasSurfaceOverlaySupport { get; set; }

        /// <summary>The SMBIOS system SKU, as Windows reports it.</summary>
        public string SystemSku { get; set; } = string.Empty;

        /// <summary>True on ARM64 Windows, whatever architecture this process itself runs as.</summary>
        public bool IsArm64 { get; set; }

        /// <summary>True when this process runs under emulation (x64 or x86 code on ARM64, or 32-bit WOW64).</summary>
        public bool IsEmulatedProcess { get; set; }

        /// <summary>"Intel", "Qualcomm", "AMD" or "Unknown", from the processor name. Informational only.</summary>
        public string ProcessorVendor { get; set; } = "Unknown";

        /// <summary>
        /// The product line ("Surface Pro", "Surface Laptop Studio", ...) or "Unknown". Informational
        /// only: hardware access is decided by probing the hardware, never by the model.
        /// </summary>
        public string ModelFamily { get; set; } = "Unknown";

        /// <summary>True when a Surface Serial Hub (the SAM's driver) interface is present.</summary>
        public bool IsSerialHubPresent { get; set; }

        /// <summary>True when the Surface System Management Framework (SMF Core) interface is present.</summary>
        public bool IsSmfCorePresent { get; set; }
    }

    public static class SurfaceDeviceDetector
    {
        private const ushort IMAGE_FILE_MACHINE_ARM64 = 0xAA64;
        private const string BiosKeyPath = @"HARDWARE\DESCRIPTION\System\BIOS";
        private const string ProcessorKeyPath = @"HARDWARE\DESCRIPTION\System\CentralProcessor\0";
        private const string SmfDeviceMarker = "SurfaceSystemManagementFramework";

        // Longest names first, so "Surface Laptop Studio 2" is not taken for a Surface Laptop.
        private static readonly string[] ModelFamilies =
        {
            "Surface Laptop Studio",
            "Surface Laptop Go",
            "Surface Laptop SE",
            "Surface Laptop",
            "Surface Pro X",
            "Surface Pro",
            "Surface Book",
            "Surface Go",
            "Surface Studio",
            "Surface Hub"
        };

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool IsWow64Process2(IntPtr hProcess, out ushort pProcessMachine, out ushort pNativeMachine);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        public static SurfaceDeviceInfo Detect()
        {
            var info = new SurfaceDeviceInfo();

            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT Manufacturer, Model, SystemSKUNumber FROM Win32_ComputerSystem");
                using var results = searcher.Get();
                foreach (ManagementObject obj in results)
                {
                    using (obj)
                    {
                        info.Manufacturer = obj["Manufacturer"]?.ToString() ?? string.Empty;
                        info.Model = obj["Model"]?.ToString() ?? string.Empty;
                        info.SystemSku = obj["SystemSKUNumber"]?.ToString()?.Trim() ?? string.Empty;
                        break;
                    }
                }
            }
            catch { }

            try
            {
                using var cpuSearcher = new ManagementObjectSearcher("SELECT Name FROM Win32_Processor");
                using var cpuResults = cpuSearcher.Get();
                foreach (ManagementObject obj in cpuResults)
                {
                    using (obj)
                    {
                        info.ProcessorName = obj["Name"]?.ToString()?.Trim() ?? string.Empty;
                        break;
                    }
                }
            }
            catch { }

            // Where WMI is unavailable or returns nothing, the SMBIOS values Windows copies into
            // the registry at boot say the same.
            if (string.IsNullOrWhiteSpace(info.Manufacturer))
                info.Manufacturer = ReadRegistryString(BiosKeyPath, "SystemManufacturer");
            if (string.IsNullOrWhiteSpace(info.Model))
                info.Model = ReadModelFromRegistry();
            if (string.IsNullOrWhiteSpace(info.SystemSku))
                info.SystemSku = ReadRegistryString(BiosKeyPath, "SystemSKU");
            if (string.IsNullOrWhiteSpace(info.ProcessorName))
                info.ProcessorName = ReadRegistryString(ProcessorKeyPath, "ProcessorNameString");

            // Both must match: Hyper-V guests also report "Microsoft Corporation" as the manufacturer.
            info.IsSurfaceDevice = info.Manufacturer.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) &&
                                  info.Model.Contains("Surface", StringComparison.OrdinalIgnoreCase);

            // Check if Surface Overlay power setting can be read
            Guid scheme = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");
            if (NativePower.PowerGetActiveScheme(IntPtr.Zero, out IntPtr ptr) == NativePower.ERROR_SUCCESS && ptr != IntPtr.Zero)
            {
                try
                {
                    scheme = Marshal.PtrToStructure<Guid>(ptr);
                }
                finally
                {
                    NativePower.LocalFree(ptr);
                }
            }

            Guid overlaySubgroup = NativePower.GUID_SURFACE_OVERLAY_SUBGROUP;
            Guid overlaySetting = NativePower.GUID_SURFACE_OVERLAY_SETTING;

            uint ret = NativePower.PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref overlaySubgroup, ref overlaySetting, out _);
            info.HasSurfaceOverlaySupport = (ret == NativePower.ERROR_SUCCESS);

            DetectArchitecture(info);
            info.ProcessorVendor = DescribeProcessorVendor(info.ProcessorName);
            info.ModelFamily = DescribeModelFamily(info.Model);
            info.IsSerialHubPresent = DeviceInterfaceEnumerator.GetPresentInterfaces(SurfaceSamClient.GUID_DEVINTERFACE_SURFACE_SERIAL_HUB).Length > 0;
            info.IsSmfCorePresent = DeviceInterfaceEnumerator.GetPresentInterfaces(SurfaceSamClient.GUID_DEVINTERFACE_SMF_CORE)
                .Any(path => path.Contains(SmfDeviceMarker, StringComparison.OrdinalIgnoreCase));

            return info;
        }

        /// <summary>The SMBIOS product name from the registry ("Surface Pro 9"), or empty.</summary>
        internal static string ReadModelFromRegistry() => ReadRegistryString(BiosKeyPath, "SystemProductName");

        private static string ReadRegistryString(string keyPath, string valueName)
        {
            try
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(keyPath);
                return key?.GetValue(valueName)?.ToString()?.Trim() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void DetectArchitecture(SurfaceDeviceInfo info)
        {
            try
            {
                if (IsWow64Process2(GetCurrentProcess(), out ushort processMachine, out ushort nativeMachine))
                {
                    info.IsArm64 = nativeMachine == IMAGE_FILE_MACHINE_ARM64;
                    // processMachine is only set for WOW64 (32-bit) processes; x64 code on ARM64 is
                    // emulated without WOW64, so this process's own architecture is checked too.
                    info.IsEmulatedProcess = processMachine != 0 ||
                        (info.IsArm64 && RuntimeInformation.ProcessArchitecture != Architecture.Arm64);
                    return;
                }
            }
            catch
            {
                // IsWow64Process2 needs Windows 10 1709 or later.
            }

            info.IsArm64 = RuntimeInformation.OSArchitecture == Architecture.Arm64;
            info.IsEmulatedProcess = RuntimeInformation.ProcessArchitecture != RuntimeInformation.OSArchitecture;
        }

        private static string DescribeProcessorVendor(string processorName)
        {
            if (processorName.Contains("Intel", StringComparison.OrdinalIgnoreCase))
                return "Intel";
            if (processorName.Contains("Snapdragon", StringComparison.OrdinalIgnoreCase) ||
                processorName.Contains("Qualcomm", StringComparison.OrdinalIgnoreCase) ||
                processorName.Contains("Microsoft SQ", StringComparison.OrdinalIgnoreCase))
                return "Qualcomm";
            if (processorName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
                processorName.Contains("Ryzen", StringComparison.OrdinalIgnoreCase))
                return "AMD";
            return "Unknown";
        }

        private static string DescribeModelFamily(string model)
        {
            foreach (string family in ModelFamilies)
            {
                if (model.Contains(family, StringComparison.OrdinalIgnoreCase))
                    return family;
            }
            return "Unknown";
        }
    }
}
