using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace BzLink.Client;

/// <summary>STA-safe OpenFileDialog for Download (Client → Master) picks.</summary>
internal static class FileDialogBridge
{
    /// <summary>Returns the chosen full path, or null if cancelled / unavailable.</summary>
    public static string? PickFile()
    {
        // Automated proof / tests can set this to skip the interactive dialog.
        var forced = Environment.GetEnvironmentVariable("BZLINK_PROOF_PICK_FILE");
        if (!string.IsNullOrWhiteSpace(forced) && File.Exists(forced))
            return forced;

        var app = Application.Current;
        if (app is null)
            return null;

        try
        {
            return app.Dispatcher.Invoke(() =>
            {
                var dlg = new OpenFileDialog
                {
                    Title = "BZ Link — send file to Master",
                    CheckFileExists = true,
                    Multiselect = false,
                };
                return dlg.ShowDialog() == true ? dlg.FileName : null;
            });
        }
        catch
        {
            return null;
        }
    }

    public static string UniqueDesktopPath(string fileName)
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        Directory.CreateDirectory(desktop);
        var safe = FileOfferSafeName(fileName);
        var dest = Path.Combine(desktop, safe);
        if (!File.Exists(dest))
            return dest;

        var stem = Path.GetFileNameWithoutExtension(safe);
        var ext = Path.GetExtension(safe);
        for (var i = 2; i < 10_000; i++)
        {
            dest = Path.Combine(desktop, $"{stem} ({i}){ext}");
            if (!File.Exists(dest))
                return dest;
        }

        return Path.Combine(desktop, $"{stem}-{Guid.NewGuid():N}{ext}");
    }

    private static string FileOfferSafeName(string fileName) =>
        BzLink.Protocol.FileOfferMessage.SanitizeFileName(fileName);
}
