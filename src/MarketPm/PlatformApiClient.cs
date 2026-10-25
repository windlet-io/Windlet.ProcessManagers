using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// The platform API, with the platform's credential (<c>X-Api-Key</c>): get-market-board on the platform's tenant, and the
/// market's commands on each account's route, naming market-pm as who each is for (<c>X-On-Behalf-Of: system:market-pm</c>).
/// A read that fails is null, never an empty market; a send that fails is false, logged, and tried again once the retry window passes.
/// </summary>
public sealed class PlatformApiClient(IHttpClientFactory httpClientFactory, MarketPmSettings settings, TimeProvider clock, ILogger<PlatformApiClient> logger)
{
    public const string ClientName = "baas";
    public const string Sender = "system:market-pm";

    public async Task<Board?> ReadBoardAsync(CancellationToken ct)
    {
        var url = $"{settings.BaasApiUrl.TrimEnd('/')}/api/best/tenants/{Uri.EscapeDataString(settings.PlatformTenantId)}/queries/get-market-board";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("X-Api-Key", settings.BaasApiKey);
            using var response = await httpClientFactory.CreateClient(ClientName).SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogError("get-market-board: HTTP {Status}", (int)response.StatusCode);
                return null;
            }
            var board = Board.Parse(await response.Content.ReadAsStringAsync(ct), out var why);
            if (board is null) logger.LogError("get-market-board answered no board: {Why}", why);
            return board;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError("get-market-board failed: {Message}", ex.GetBaseException().Message);
            return null;
        }
    }

    public async Task<bool> SendAsync(MarketCommand command, CancellationToken ct)
    {
        var url = $"{settings.BaasApiUrl.TrimEnd('/')}/api/best/tenants/{Uri.EscapeDataString(command.TenantId)}/commands";
        var envelope = new JsonObject
        {
            ["specversion"] = "1.0",
            ["id"] = command.Id,
            ["source"] = "market-pm",
            ["type"] = command.Type,
            ["datacontenttype"] = "application/json",
            ["dataschema"] = $"{command.Schema}/1.0",
            ["time"] = clock.GetUtcNow().UtcDateTime.ToString("O"),
            ["data"] = command.Data.DeepClone()
        };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(envelope.ToJsonString(), Encoding.UTF8, "application/cloudevents+json")
            };
            request.Headers.Add("X-Api-Key", settings.BaasApiKey);
            request.Headers.Add("X-On-Behalf-Of", Sender);
            using var response = await httpClientFactory.CreateClient(ClientName).SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Created) return true;
            logger.LogError("{Schema} for {Tenant} ({Id}) answered HTTP {Status}: {Body}", command.Schema, command.TenantId, command.Id, (int)response.StatusCode,
                await response.Content.ReadAsStringAsync(ct));
            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError("{Schema} for {Tenant} ({Id}) failed: {Message}", command.Schema, command.TenantId, command.Id, ex.GetBaseException().Message);
            return false;
        }
    }
}
