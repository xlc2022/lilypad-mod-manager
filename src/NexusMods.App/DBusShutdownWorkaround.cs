using System.Reflection;
using Microsoft.Extensions.Logging;

namespace NexusMods.App;

/// <summary>
/// Lilypad: works around a crash when the app closes on a Linux desktop.
/// </summary>
/// <remarks>
/// Avalonia keeps a session DBus connection (desktop portal settings, input methods) whose signal handlers
/// run on the UI dispatcher. Once the dispatcher has shut down, the next DBus signal can't be delivered:
/// Tmds.DBus then disconnects, tries to report that to the same handlers on the dead dispatcher, and the
/// resulting <see cref="TaskCanceledException"/> escapes on a thread pool thread and ends the process
/// with SIGABRT. Closing the connection while the dispatcher is still running avoids this.
/// </remarks>
internal static class DBusShutdownWorkaround
{
    /// <summary>
    /// Closes Avalonia's shared DBus connection, if it opened one. Call on the UI thread before the dispatcher shuts down.
    /// </summary>
    public static void CloseAvaloniaDBusConnection(ILogger logger)
    {
        if (!OperatingSystem.IsLinux()) return;

        try
        {
            // Avalonia.FreeDesktop.DBusHelper is internal. Read the field rather than the property,
            // because the property opens a connection when there isn't one yet.
            var helperType = Type.GetType("Avalonia.FreeDesktop.DBusHelper, Avalonia.FreeDesktop", throwOnError: false);
            var field = helperType?.GetField("s_defaultConntection", BindingFlags.Static | BindingFlags.NonPublic)
                        ?? helperType?.GetField("s_defaultConnection", BindingFlags.Static | BindingFlags.NonPublic);
            if (field is null)
            {
                logger.LogDebug("Avalonia's DBus connection field wasn't found, skipping the shutdown workaround");
                return;
            }

            if (field.GetValue(null) is IDisposable connection)
            {
                connection.Dispose();
                logger.LogDebug("Closed Avalonia's DBus connection before UI shutdown");
            }
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Failed to close Avalonia's DBus connection before UI shutdown");
        }
    }
}
