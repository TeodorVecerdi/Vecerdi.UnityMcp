using System;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Unity.Scripting.LifecycleManagement;
using UnityEditor;
using Vecerdi.Extensions.Lifetime;
using Vecerdi.Extensions.UnityCore.Logging;

namespace Vecerdi.UnityMcp.Commands;

/// <summary>
/// Carries a store's state across domain reloads (#556) as one JSON string in <see cref="SessionState"/>: saved when the
/// code lifetime stops for a reload, restored when the next code load starts. The scope is the editor process, which
/// is also the scope of everything the stores describe; quitting saves nothing.
/// </summary>
[NoAutoStaticsCleanup]
internal static class SessionSnapshot {
    private static readonly ILogger s_Logger = Loggers.For(nameof(SessionSnapshot));

    private static readonly JsonSerializerOptions s_Json = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>The state saved under <paramref name="key"/> before the last reload, or null.</summary>
    public static T? Restore<T>(string key) where T : class {
        var json = SessionState.GetString(key, "");
        if (json.Length == 0) return null;

        try {
            return JsonSerializer.Deserialize<T>(json, s_Json);
        } catch (Exception ex) {
            // A snapshot from another plugin version, say; start over rather than fail the server's startup.
            s_Logger.LogWarning(ex, "Discarding the MCP state saved under {Key}", key);
            return null;
        } finally {
            SessionState.EraseString(key);
        }
    }

    /// <summary>Save <paramref name="capture"/>'s result under <paramref name="key"/> each time the code reloads.</summary>
    public static void SaveOnReload<T>(string owner, string key, Func<T> capture) {
        CodeLifetime.OnStopping(owner, ending => {
            if (ending != CodeLifetimeEnd.Reload) return;

            try {
                SessionState.SetString(key, JsonSerializer.Serialize(capture(), s_Json));
            } catch (Exception ex) {
                s_Logger.LogError(ex, "Could not save the MCP state under {Key}; it is lost with this reload", key);
            }
        });
    }
}
