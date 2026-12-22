namespace WyvernCenter.Core.Monitoring;

public static class GpuTemp
{
    /// <summary>
    /// The firmware's GPU temperature with one meaning for "off": some laptops report 0 for a sleeping GPU, others 255
    /// (MSI's own software shows both as N/A). Both come out as 0; null still means the reading failed.
    /// </summary>
    public static int? FromEc(int? raw) => raw == 255 ? 0 : raw;
}
