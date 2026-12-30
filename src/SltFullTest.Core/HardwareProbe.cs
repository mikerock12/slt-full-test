using System.Management;
using System.Runtime.InteropServices;

namespace SltFullTest.Core;

public static class HardwareProbe
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    public static (long TotalMb, long FreeMb) GetMemoryMegabytes()
    {
        var mem = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (GlobalMemoryStatusEx(ref mem))
        {
            return ((long)(mem.ullTotalPhys / (1024 * 1024)), (long)(mem.ullAvailPhys / (1024 * 1024)));
        }
        return (0, 0);
    }

    public static double? TryReadAcpiTemperatureCelsius()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            double? maxTemp = null;
            foreach (var obj in searcher.Get())
            {
                if (obj["CurrentTemperature"] is uint raw && raw > 2732)
                {
                    var c = (raw / 10.0) - 273.15;
                    if (c is > 5 and < 125 && (!maxTemp.HasValue || c > maxTemp.Value))
                        maxTemp = Math.Round(c, 1);
                }
            }
            return maxTemp;
        }
        catch
        {
            return null;
        }
    }

    public static HardwareSummary CollectSummary()
    {
        var (totalMb, freeMb) = GetMemoryMegabytes();
        string cpu = "Desconhecido";
        string board = "Desconhecida";
        string bios = "Desconhecida";
        var ramModules = new List<string>();
        var gpus = new List<string>();
        var disks = new List<string>();

        try
        {
            using var s = new ManagementObjectSearcher("SELECT Name FROM Win32_Processor");
            foreach (var o in s.Get()) { cpu = o["Name"]?.ToString()?.Trim() ?? cpu; break; }
        }
        catch { }

        try
        {
            using var s = new ManagementObjectSearcher("SELECT Manufacturer, Product FROM Win32_BaseBoard");
            foreach (var o in s.Get()) { board = $"{o["Manufacturer"]} {o["Product"]}".Trim(); break; }
        }
        catch { }

        try
        {
            using var s = new ManagementObjectSearcher("SELECT SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS");
            foreach (var o in s.Get()) { bios = o["SMBIOSBIOSVersion"]?.ToString()?.Trim() ?? bios; break; }
        }
        catch { }

        try
        {
            using var s = new ManagementObjectSearcher("SELECT Manufacturer, PartNumber, Capacity, Speed, DeviceLocator FROM Win32_PhysicalMemory");
            foreach (var o in s.Get())
            {
                var capGb = o["Capacity"] is ulong c ? c / (1024UL * 1024UL * 1024UL) : 0;
                var mfr = o["Manufacturer"]?.ToString()?.Trim() ?? "RAM";
                var part = o["PartNumber"]?.ToString()?.Trim() ?? "";
                var speed = o["Speed"]?.ToString()?.Trim() ?? "?";
                var slot = o["DeviceLocator"]?.ToString()?.Trim() ?? "";
                ramModules.Add($"{slot}: {mfr} {part} ({capGb} GB @ {speed} MHz)".Trim());
            }
        }
        catch { }

        try
        {
            using var s = new ManagementObjectSearcher("SELECT Name, DriverVersion FROM Win32_VideoController");
            foreach (var o in s.Get())
            {
                var name = o["Name"]?.ToString()?.Trim();
                var drv = o["DriverVersion"]?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(name))
                    gpus.Add(string.IsNullOrWhiteSpace(drv) ? name : $"{name} (driver {drv})");
            }
        }
        catch { }

        try
        {
            using var s = new ManagementObjectSearcher("SELECT Model, Size, Status FROM Win32_DiskDrive");
            foreach (var o in s.Get())
            {
                var model = o["Model"]?.ToString()?.Trim() ?? "Disco";
                var sizeGb = o["Size"] is ulong sz ? sz / (1000UL * 1000UL * 1000UL) : 0;
                var status = o["Status"]?.ToString()?.Trim() ?? "OK";
                disks.Add($"{model} ({sizeGb} GB · {status})");
            }
        }
        catch { }

        return new HardwareSummary
        {
            CpuName = cpu,
            LogicalProcessors = Environment.ProcessorCount,
            TotalRamMb = totalMb,
            FreeRamMb = freeMb,
            RamModules = ramModules,
            GpuNames = gpus,
            Disks = disks,
            Motherboard = board,
            BiosVersion = bios
        };
    }
}
