using AssetStudio;
using AssetStudio.GEngine;
using WinForms = System.Windows.Forms;

namespace GEngineAssetStudio;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        WinForms.Application.SetHighDpiMode(WinForms.HighDpiMode.PerMonitorV2);
        string? initial = null, capturePath = null, selection = null;
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index] == "--capture" && index + 1 < args.Length) capturePath = args[++index];
            else if (args[index] == "--select" && index + 1 < args.Length) selection = args[++index];
            else initial ??= args[index];
        }

        IAssetStudioPlugin plugin = new GEnginePlugin();
        using var app = new ViewerApp(plugin, initial, capturePath, selection);
        app.Run();
    }
}
