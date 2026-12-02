using System;
using System.Security.Cryptography;
using UnityEditor;

namespace Vecerdi.UnityMcp;

/// <summary>
/// The bearer token a client has to present to this editor's MCP server (#679): 256 random bits, base64. Kept in
/// <see cref="SessionState"/>, so it survives domain reloads (a bridge reconnecting after a recompile still holds a
/// valid token) and changes when the editor restarts. Clients read it from this editor's discovery entry.
/// </summary>
internal static class McpAccessToken {
    private const string SessionKey = "Vecerdi.UnityMcp.AccessToken";

    public static string GetOrCreate() {
        var token = SessionState.GetString(SessionKey, "");
        if (token.Length > 0) return token;

        var bytes = new byte[32];
        using (var random = RandomNumberGenerator.Create()) {
            random.GetBytes(bytes);
        }

        token = Convert.ToBase64String(bytes);
        SessionState.SetString(SessionKey, token);
        return token;
    }
}
