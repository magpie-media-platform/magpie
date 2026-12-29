using System;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Magpie.Extensions.Deluge;

internal sealed class DelugeSession(HttpClient httpClient, Uri endpoint, string password)
{
    internal static readonly HttpRequestOptionsKey<string> AuthenticationScopeKey = new("Deluge.Authentication");

    private readonly string _authenticationScope =
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{endpoint.AbsolutePath}\n{password}")));

    private string? _cookie;
    private int _requestId;

    internal async Task ConnectAsync(CancellationToken cancellationToken)
    {
        var login = await SendAsync("auth.login", [password], cancellationToken).ConfigureAwait(false);
        if (!login.GetBoolean())
        {
            throw new HttpRequestException("Invalid Deluge Web UI password.", null, HttpStatusCode.Unauthorized);
        }

        var connected = await IsConnectedAsync(cancellationToken).ConfigureAwait(false);
        var hosts = await SendAsync("web.get_hosts", [], cancellationToken).ConfigureAwait(false);
        if (hosts.GetArrayLength() != 1)
        {
            throw new ValidationException("Configure exactly one daemon in the Deluge Web UI.");
        }

        var hostId = hosts[0][0].GetString();
        if (string.IsNullOrWhiteSpace(hostId))
        {
            throw new JsonException();
        }

        if (connected)
        {
            return;
        }

        await SendAsync("web.connect", [hostId], cancellationToken).ConfigureAwait(false);
        if (!await IsConnectedAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new HttpRequestException("The Deluge daemon is offline.");
        }
    }

    internal async Task<JsonElement> SendAsync(
        string method,
        object[] parameters,
        CancellationToken cancellationToken)
    {
        var id = ++_requestId;
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(
                new
                {
                    method,
                    @params = parameters,
                    id
                },
                new MediaTypeHeaderValue("application/json"))
        };
        request.Options.Set(AuthenticationScopeKey, _authenticationScope);
        if (_cookie is not null)
        {
            request.Headers.Add("Cookie", _cookie);
        }

        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            _cookie = string.Join("; ", cookies.Select(header => header.Split(';')[0]));
        }

        var rpc = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken).ConfigureAwait(false);
        if (rpc.GetProperty("id").GetInt32() != id)
        {
            throw new JsonException("Deluge returned a different request ID.");
        }

        var error = rpc.GetProperty("error");
        if (error.ValueKind != JsonValueKind.Null)
        {
            if (error.GetProperty("code").GetInt32() == 1)
            {
                throw new HttpRequestException("Deluge requires authentication.", null, HttpStatusCode.Unauthorized);
            }

            throw new InvalidOperationException($"Deluge rejected {method}.");
        }

        return rpc.GetProperty("result");
    }

    private async Task<bool> IsConnectedAsync(CancellationToken cancellationToken)
    {
        var result = await SendAsync("web.connected", [], cancellationToken).ConfigureAwait(false);
        return result.GetBoolean();
    }
}
