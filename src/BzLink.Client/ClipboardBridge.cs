using System.Windows;

namespace BzLink.Client;

/// <summary>STA-safe text clipboard access for session worker threads.</summary>
internal static class ClipboardBridge
{
    public static void SetText(string text)
    {
        var app = Application.Current;
        if (app is null)
            return;

        try
        {
            app.Dispatcher.Invoke(() =>
            {
                try
                {
                    // Clipboard.SetText rejects empty/null; clear instead.
                    if (string.IsNullOrEmpty(text))
                        Clipboard.Clear();
                    else
                        Clipboard.SetText(text);
                }
                catch
                {
                    // Clipboard can be locked by another process.
                }
            });
        }
        catch
        {
            // Dispatcher unavailable during shutdown.
        }
    }

    public static string GetText()
    {
        var app = Application.Current;
        if (app is null)
            return string.Empty;

        try
        {
            return app.Dispatcher.Invoke(() =>
            {
                try
                {
                    return Clipboard.ContainsText() ? Clipboard.GetText() : string.Empty;
                }
                catch
                {
                    return string.Empty;
                }
            });
        }
        catch
        {
            return string.Empty;
        }
    }
}
