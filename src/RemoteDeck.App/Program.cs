using System;
using System.Linq;
using System.Reflection;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.Shadcn;
using AwAUI.UI;

namespace RemoteDeck.App;

public static class Program {
    public static string? StartupRole { get; private set; }
    public static bool ForceSoftwareRender { get; private set; }
    public static string DefaultServerUrl { get; private set; } = string.Empty;

    public static int Main(string[] args) {
        DefaultServerUrl = typeof(Program).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "DefaultServerUrl")?.Value ?? string.Empty;

        foreach (string arg in args) {
            if (arg.StartsWith("--role=", StringComparison.OrdinalIgnoreCase)) {
                StartupRole = arg["--role=".Length..].Trim().ToLowerInvariant();
            } else if (string.Equals(arg, "--software", StringComparison.OrdinalIgnoreCase)) {
                ForceSoftwareRender = true;
            }
        }

        return AwAppBuilder.Create()
            .UseShadcnTheme()
#if DEBUG
            .UseDevToolsPanel()
#endif
            .Run<RemoteDeckApplication>(args);
    }
}

public sealed class RemoteDeckApplication : Application {
    protected override Node? CreateMainView() => new App();

    protected override void ConfigureMainWindow(WindowOptions options) {
        options.Title = "RemoteDeck";
        options.Size = new Size(1040, 680);
    }
}
