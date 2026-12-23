using CommunityToolkit.Mvvm.ComponentModel;

namespace Vision.App.Model;

// MARK: - Long runs: Keep computer awake and waiting out usage limits (Settings › General › Power, › Usage limits)

public sealed partial class AppConfig
{
    /// <summary>"Keep computer awake": while on, the PC doesn't idle-sleep at all, whether or not an agent is working (on top of
    /// the hold Vision always takes while agents work). See <see cref="AgentHost.ReconcileKeepComputerAwake"/>. Vision for macOS's
    /// "power.keepAwake.v1"; stored under "power" only while on.</summary>
    [ObservableProperty] private bool _keepComputerAwake;

    /// <summary>With <see cref="KeepComputerAwake"/>: the display stays on too.</summary>
    [ObservableProperty] private bool _keepDisplayAwake;

    /// <summary>The Power settings as settings.json holds them; absent while both are off.</summary>
    internal sealed class StoredPower
    {
        public bool? KeepAwake { get; set; }
        public bool? KeepDisplayAwake { get; set; }
    }

    private void ReadPower(StoredPower? stored)
    {
        KeepComputerAwake = stored?.KeepAwake ?? false;
        KeepDisplayAwake = stored?.KeepDisplayAwake ?? false;
    }

    private StoredPower? WritePower() => KeepComputerAwake || KeepDisplayAwake
        ? new StoredPower { KeepAwake = KeepComputerAwake ? true : null, KeepDisplayAwake = KeepDisplayAwake ? true : null }
        : null;
}
