using FomodInstaller.Interface;
using FomodInstaller.Interface.ui;

namespace NexusMods.Games.FOMOD.CoreDelegates;

/// <summary>
/// What the FOMOD library calls while it runs the script of one mod. Holds the state of that installation, so every
/// installation needs its own.
/// </summary>
public sealed class InstallerDelegates(
    IContextDelegates context,
    IPluginDelegates plugin,
    IUIDelegates ui) : ICoreDelegates
{
    public IContextDelegates context { get; } = context;
    public IIniDelegates ini => throw new NotImplementedException();
    public IPluginDelegates plugin { get; } = plugin;
    public IUIDelegates ui { get; } = ui;
}
