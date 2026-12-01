using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using PolyTerm.App.Theming;
using PolyTerm.App.ViewModels;

namespace PolyTerm.App.Views;

/// <summary>
/// SPIKE (#440/#441), throwaway. With POLYTERM_SPIKE_SNAPSHOTS=&lt;dir&gt;, renders this window to PNG for
/// several theme and icon-pack combinations, switching while running, then exits. Lets the spike be
/// checked where the terminal has no screen-recording permission.
/// </summary>
public sealed partial class MainWindow
{
    private async Task RunSpikeSnapshotsAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        await Task.Delay(1500).ConfigureAwait(true);
        if (DataContext is not MainViewModel vm) return;

        foreach (var node in vm.ConnectionTree.RootNodes) node.IsExpanded = true;
        vm.BroadcastEnabled = true;
        vm.ConnectionError = "Example error banner: connection refused (spike snapshot)";

        (string Theme, string Pack)[] combos =
        [
            ("Dark", "classic"), ("Dark", "lucide"), ("nord", "lucide"),
            ("Light", "lucide"), ("solarized-light", "lucide"), ("nord", "classic"),
        ];
        foreach (var (theme, pack) in combos)
        {
            App.ApplyTheme(theme);
            IconPacks.Select(pack);
            await Task.Delay(400).ConfigureAwait(true);
            Save(Path.Combine(dir, $"{theme}-{pack}.png"));
        }

        // The stateful recording toggle (#441), in a layout that puts it on the toolbar.
        App.Settings.ToolbarMain = ["action.connection.new", "action.recording.toggle", "separator", "action.broadcast.toggle", "action.unknown.fromNewerBuild", "spacer", "action.app.exit"];
        BuildToolbar();
        App.ApplyTheme("Dark");
        await Task.Delay(400).ConfigureAwait(true);
        Save(Path.Combine(dir, "layout-custom.png"));

        Dispatcher.UIThread.Post(Close);
    }

    private void Save(string file)
    {
        var size = new PixelSize((int)Bounds.Width, (int)Bounds.Height);
        using var bitmap = new RenderTargetBitmap(size, new Vector(96, 96));
        bitmap.Render(this);
#pragma warning disable CS0618 // throwaway spike code
        bitmap.Save(file);
#pragma warning restore CS0618
    }
}
