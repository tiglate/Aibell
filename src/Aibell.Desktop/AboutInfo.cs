using System.Reflection;
using System.Runtime.InteropServices;
using Aibell.Application.Plugins;
using Aibell.Application.Settings;
using Aibell.Desktop.Localization;
using Aibell.Desktop.ViewModels;
using Aibell.Desktop.Services;

namespace Aibell.Desktop;

/// <summary>How a row on the About window's Features tab is drawn: a green dot for something that works, a grey one for something that does not.</summary>
public enum AboutState { Available, Unavailable }

/// <summary>One line of the Features tab: a capability and its state in this run.</summary>
public sealed record AboutRow(string Label, string Value, AboutState State);

public sealed record AboutSection(string Title, IReadOnlyList<AboutRow> Rows);

/// <summary>
/// Everything the About window shows, gathered once when it opens so the window itself stays a plain view (and testable with
/// made-up data). The version, author and copyright come from the assembly, which gets them from <c>Directory.Build.props</c>.
/// </summary>
public sealed record AboutInfo(string Name, string Version, string Author, string Copyright, string License, IReadOnlyList<AboutSection> Features)
{
    public static readonly Uri ProjectUri = new("https://github.com/tiglate/Aibell");

    /// <param name="hasMediaSession">Whether MPRIS (Linux) or the system media controls (Windows) are connected.</param>
    /// <param name="hasDisc">Whether the Audio CD view is wired up in this host.</param>
    /// <param name="hasDevices">Whether the Devices view is wired up in this host.</param>
    /// <param name="hasPodcasts">Whether the Podcasts view is wired up in this host.</param>
    /// <param name="hasAudiobooks">Whether the Audiobooks view is wired up in this host.</param>
    public static AboutInfo Collect(MainWindowViewModel viewModel, bool hasMediaSession, bool hasDisc = true, bool hasDevices = true, bool hasPodcasts = true, bool hasAudiobooks = true)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        Assembly assembly = typeof(AboutInfo).Assembly;
        string version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? assembly.GetName().Version?.ToString() ?? "";
        int build = version.IndexOf('+', StringComparison.Ordinal);
        if (build >= 0) version = version[..build];
        return new AboutInfo(
            "Aibell",
            version,
            assembly.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company ?? "Tiglate Pileser III",
            assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright ?? "",
            "MIT",
            [
                PlaybackSection(viewModel.ActivePlaybackEngine, viewModel.CanUseEqualizer),
                DesktopSection(hasMediaSession, viewModel.CanShowDesktopNotifications),
                ContentSection(viewModel, hasDisc, hasDevices, hasPodcasts, hasAudiobooks),
                SystemSection()
            ]);
    }

    private static AboutRow Row(string label, bool available) =>
        Row(label, available, Loc.Get("About.Status.Available"), Loc.Get("About.Status.Unavailable"));

    private static AboutRow Row(string label, bool available, string whenAvailable, string whenNot) =>
        new(label, available ? whenAvailable : whenNot, available ? AboutState.Available : AboutState.Unavailable);

    private static AboutSection PlaybackSection(PlaybackEngineKind active, bool equalizer)
    {
        string engine = EngineLabel(active);
        List<AboutRow> rows = [new AboutRow(Loc.Get("About.Engine"), engine, AboutState.Available)];
        foreach (PlaybackEngineKind kind in PlaybackEngineChooser.Offered)
        {
            rows.Add(kind == active
                ? new(EngineLabel(kind), Loc.Get("About.Status.InUse"), AboutState.Available)
                : Row(EngineLabel(kind), PlaybackEngineChooser.IsAvailable(kind, out _)));
        }
        rows.Add(Row(Loc.Get("Equalizer.Title"), equalizer));
        return new AboutSection(Loc.Get("About.Section.Playback"), rows);
    }

    private static string EngineLabel(PlaybackEngineKind kind) => kind switch
    {
        PlaybackEngineKind.PipeWire => Loc.Get("About.Engine.PipeWire"),
        PlaybackEngineKind.Alsa => Loc.Get("About.Engine.Alsa"),
        _ => Loc.Get("About.Engine.Wasapi"),
    };

    private static AboutSection DesktopSection(bool mediaSession, bool notifications) => new(Loc.Get("About.Section.Desktop"),
    [
        Row(Loc.Get("About.Feature.MediaControls"), mediaSession),
        Row(Loc.Get("About.Feature.Notifications"), notifications)
    ]);

    private static AboutSection ContentSection(MainWindowViewModel viewModel, bool disc, bool devices, bool podcasts, bool audiobooks)
    {
        List<AboutRow> rows =
        [
            Row(Loc.Get("Sidebar.Radio"), viewModel.CanUseRadio),
            Row(Loc.Get("About.Feature.Catalog"), viewModel.CanUseRadioCatalog),
            Row(Loc.Get("Sidebar.Podcasts"), podcasts),
            Row(Loc.Get("Sidebar.Audiobooks"), audiobooks),
            Row(Loc.Get("Sidebar.AudioCd"), disc),
            Row(Loc.Get("Sidebar.Devices"), devices),
            Row(Loc.Get("About.Feature.OnlineLookup"), viewModel.OnlineLookupAllowed, Loc.Get("About.Status.On"), Loc.Get("About.Status.Off"))
        ];
        IReadOnlyList<PluginEntry> plugins = viewModel.PluginAdministration?.List() ?? [];
        string[] running = [.. plugins.Where(plugin => plugin.IsRunning).Select(plugin => plugin.Name)];
        rows.Add(running.Length > 0
            ? new AboutRow(Loc.Get("About.Feature.Plugins"), string.Join(", ", running), AboutState.Available)
            : new AboutRow(Loc.Get("About.Feature.Plugins"), Loc.Get("About.Status.None"), AboutState.Unavailable));
        return new AboutSection(Loc.Get("About.Section.Content"), rows);
    }

    private static AboutSection SystemSection() => new(Loc.Get("About.Section.System"),
    [
        new AboutRow(".NET", RuntimeInformation.FrameworkDescription.Replace(".NET ", "", StringComparison.Ordinal), AboutState.Available),
        new AboutRow("Avalonia", typeof(Avalonia.Application).Assembly.GetName().Version?.ToString(3) ?? "", AboutState.Available),
        new AboutRow(Loc.Get("About.System.Os"), RuntimeInformation.OSDescription, AboutState.Available),
        new AboutRow(Loc.Get("About.System.Language"), System.Globalization.CultureInfo.CurrentUICulture.NativeName, AboutState.Available)
    ]);
}
