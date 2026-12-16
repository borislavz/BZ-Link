using System.Diagnostics;
using System.Reflection;

namespace BzLink.Protocol;

public static class AppVersion
{
    /// <summary>Short display version, e.g. v1.0.0 (from FileVersion / InformationalVersion).</summary>
    public static string Display
    {
        get
        {
            try
            {
                var path = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(path))
                {
                    var info = FileVersionInfo.GetVersionInfo(path);
                    var file = info.FileVersion;
                    if (!string.IsNullOrWhiteSpace(file))
                        return "v" + TrimVersion(file);

                    var product = info.ProductVersion;
                    if (!string.IsNullOrWhiteSpace(product))
                    {
                        var core = product.Split('+', StringSplitOptions.RemoveEmptyEntries)[0].Trim();
                        if (!string.IsNullOrWhiteSpace(core))
                            return "v" + TrimVersion(core);
                    }
                }
            }
            catch
            {
                // ignore
            }

            var asm = Assembly.GetEntryAssembly()?.GetName().Version;
            return asm is null ? "v1.0.3" : $"v{asm.Major}.{asm.Minor}.{asm.Build}";
        }
    }

    private static string TrimVersion(string version)
    {
        var parts = version.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 3)
            return $"{parts[0]}.{parts[1]}.{parts[2]}";
        return version;
    }
}
