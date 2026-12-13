// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// An OAuth client registered with a tracker: its ID and secret.
/// </summary>
/// <param name="ClientID">The client ID.</param>
/// <param name="ClientSecret">The client secret; never logged.</param>
public sealed record OAuthCredentials(string ClientID, string? ClientSecret)
{
    /// <summary>Whether a client ID is set.</summary>
    public bool IsSet => !string.IsNullOrWhiteSpace(ClientID);

    /// <inheritdoc/>
    public override string ToString() => $"OAuthCredentials {{ ClientID = {ClientID} }}";
}

/// <summary>
/// The tokens a tracker hands out for a user.
/// </summary>
/// <param name="AccessToken">The access token.</param>
/// <param name="RefreshToken">The refresh token, when the tracker gives one.</param>
/// <param name="ExpiresAt">When the access token expires, when the tracker says.</param>
public sealed record TokenSet(string AccessToken, string? RefreshToken, DateTimeOffset? ExpiresAt)
{
    /// <inheritdoc/>
    public override string ToString() => $"TokenSet {{ ExpiresAt = {ExpiresAt?.ToString("u") ?? "unknown"} }}";
}

/// <summary>
/// The OAuth half of a tracker: the authorize page, the code exchange, the
/// refresh and a read-only "who am I".
/// </summary>
public interface ITrackerOAuth
{
    /// <summary>The tracker's ID (<see cref="TrackerIDs"/>).</summary>
    string ID { get; }

    /// <summary>The tracker's name, for pages and the log.</summary>
    string Name { get; }

    /// <summary>Whether the tracker needs a PKCE verifier.</summary>
    bool UsesPkce { get; }

    /// <summary>
    /// The authorize page to send the user's browser to.
    /// </summary>
    string BuildAuthorizeUrl(OAuthCredentials client, string redirectUri, string state, string? codeChallenge);

    /// <summary>
    /// Exchanges an authorization code for tokens.
    /// </summary>
    /// <exception cref="TrackerException">The exchange failed.</exception>
    Task<TokenSet> ExchangeCodeAsync(OAuthCredentials client, string code, string redirectUri, string? codeVerifier, CancellationToken cancellationToken);

    /// <summary>
    /// Gets new tokens with a refresh token.
    /// </summary>
    /// <exception cref="TrackerAuthException">The tracker refused the refresh token.</exception>
    /// <exception cref="TrackerException">The refresh failed otherwise.</exception>
    Task<TokenSet> RefreshAsync(OAuthCredentials client, string refreshToken, CancellationToken cancellationToken);

    /// <summary>
    /// The name of the account the token belongs to (a read-only request).
    /// </summary>
    /// <exception cref="TrackerException">The request failed.</exception>
    Task<string?> GetViewerNameAsync(string accessToken, CancellationToken cancellationToken);
}

/// <summary>
/// PKCE values. MyAnimeList only supports the <c>plain</c> method, where the
/// challenge is the verifier itself.
/// </summary>
public static class Pkce
{
    private const string Unreserved = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~";

    /// <summary>
    /// A new verifier: 128 characters from the unreserved set (RFC 7636 allows 43 to 128).
    /// </summary>
    public static string NewVerifier(int length = 128)
    {
        if (length is < 43 or > 128)
            throw new ArgumentOutOfRangeException(nameof(length), "A PKCE verifier has 43 to 128 characters.");
        return RandomNumberGenerator.GetString(Unreserved, length);
    }

    /// <summary>
    /// The challenge for a verifier under the <c>plain</c> method.
    /// </summary>
    public static string PlainChallenge(string verifier) => verifier;

    /// <summary>
    /// Whether a verifier is well formed.
    /// </summary>
    public static bool IsValidVerifier(string? verifier)
        => verifier is { Length: >= 43 and <= 128 } && verifier.AsSpan().IndexOfAnyExcept(Unreserved) < 0;

    /// <summary>
    /// A new random state value: 32 bytes, base64url.
    /// </summary>
    public static string NewState()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// Posts to a tracker's OAuth token endpoint and reads the tokens. The body
/// and the answer are never logged or put in an exception message; only the
/// OAuth <c>error</c> code is. A refresh counts as refused only when the
/// tracker says the refresh token itself is no good; any other answer (a
/// firewall's page, a refused client) leaves the tokens as they are.
/// </summary>
internal static class OAuthTokenEndpoint
{
    public static async Task<TokenSet> PostAsync(HttpClient http, RequestGate gate, string url, Func<HttpContent> content, string trackerName, bool isRefresh, TimeProvider time, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        // A refresh under way is finished even when Shoko stops: once the tracker has handed out
        // new tokens the old ones are gone, so dropping the answer would disconnect the user.
        var sending = isRefresh ? CancellationToken.None : cancellationToken;
        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content() };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await http.SendAsync(request, sending).ConfigureAwait(false);
        }
        catch (Exception ex) when (!sending.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException)
        {
            throw new TrackerException($"{trackerName} could not be reached for a token: {ex.GetType().Name}.", isTransient: true);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (response.StatusCode is HttpStatusCode.TooManyRequests || status >= 500)
                throw new TrackerException($"{trackerName}'s token endpoint answered HTTP {status}.", isTransient: true);

            JsonObject? json;
            try
            {
                var text = await response.Content.ReadAsStringAsync(sending).ConfigureAwait(false);
                json = JsonNode.Parse(text) as JsonObject;
            }
            catch (JsonException)
            {
                json = null;
            }

            if (!response.IsSuccessStatusCode || Str(json?["access_token"]) is not { Length: > 0 } accessToken)
            {
                var error = SafeErrorCode(json);
                if (isRefresh)
                {
                    if (status is 400 or 401 && IsGrantGone(status, error, json))
                        throw new TrackerAuthException($"{trackerName} refused the refresh token (HTTP {status}, {error}).");
                    if (error is "invalid_client" or "unauthorized_client")
                        throw new TrackerClientException($"{trackerName} refused the plugin's API client (HTTP {status}, {error}).");
                    throw new TrackerException($"{trackerName}'s token endpoint answered HTTP {status}{(error is null ? "" : $" ({error})")} without a token.", isTransient: true);
                }

                if (status is 400 or 401)
                    throw new TrackerAuthException($"{trackerName} refused the authorization code (HTTP {status}{(error is null ? "" : $", {error}")}).");
                throw new TrackerException($"{trackerName}'s token endpoint answered HTTP {status}{(error is null ? "" : $" ({error})")} without a token.", isTransient: false);
            }

            var refresh = Str(json!["refresh_token"]);
            DateTimeOffset? expiresAt = json["expires_in"] is JsonValue e && e.TryGetValue<long>(out var seconds) && seconds > 0
                ? time.GetUtcNow() + TimeSpan.FromSeconds(seconds)
                : null;
            return new TokenSet(accessToken, string.IsNullOrEmpty(refresh) ? null : refresh, expiresAt);
        }
    }

    // "invalid_grant" is OAuth's word for a token that expired or was revoked. Servers built on
    // league/oauth2-server say "invalid_request" with HTTP 401 and "The refresh token is invalid." instead.
    private static bool IsGrantGone(int status, string? error, JsonObject? json)
        => error is "invalid_grant"
            || status is 401 && error is "invalid_request" && Str(json?["message"] ?? json?["error_description"]) is { } message && message.Contains("refresh token", StringComparison.OrdinalIgnoreCase);

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    // Only a short, plain OAuth error code ("invalid_grant") is kept; anything else could echo a secret.
    private static string? SafeErrorCode(JsonObject? json)
        => Str(json?["error"]) is { Length: > 0 and <= 40 } error && error.AsSpan().IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyz_") < 0 ? error : null;
}
