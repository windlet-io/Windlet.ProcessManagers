using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// The platform API, with the platform's credential (<c>X-Api-Key</c>): get-market-board on the platform's tenant, and the
/// market's commands on each account's route, naming market-pm as who each is for (<c>X-On-Behalf-Of: system:market-pm</c>);
/// list-unsent-invitations on the platform's tenant, and send-invitation-email naming the invitation process manager.
/// A read that fails is null, never an empty market; a send that fails is false, logged, and tried again once the retry window passes.
/// </summary>
public sealed class PlatformApiClient(IHttpClientFactory httpClientFactory, MarketPmSettings settings, TimeProvider clock, ILogger<PlatformApiClient> logger)
{
    public const string ClientName = "baas";

    /// <summary>One call's bound, a read's retries included, is CallSeconds: an attempt is never cut before the API's own settle bound
    /// answers it (Windlet.Ui#187), and the circuit breaker samples at least twice an attempt, as the handler requires. A command is sent
    /// once per call: what the API did not take is the loop's to send again, after RetrySeconds (SendAsync's false).</summary>
    public static void Bound(HttpStandardResilienceOptions options, MarketPmSettings settings)
    {
        var call = TimeSpan.FromSeconds(settings.CallSeconds);
        options.AttemptTimeout.Timeout = call;
        options.TotalRequestTimeout.Timeout = call;
        options.CircuitBreaker.SamplingDuration = call * 2;
        options.Retry.DisableForUnsafeHttpMethods();
    }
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

    /// <summary>The answers whose email was neither sent nor refused, posted within the week; null when the read fails, never an empty list.</summary>
    public async Task<IReadOnlyList<SupportReplyToEmail>?> ListUnsentSupportRepliesAsync(CancellationToken ct)
    {
        var url = $"{settings.BaasApiUrl.TrimEnd('/')}/api/best/tenants/{Uri.EscapeDataString(settings.PlatformTenantId)}/queries/list-unsent-support-replies";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("X-Api-Key", settings.BaasApiKey);
            using var response = await httpClientFactory.CreateClient(ClientName).SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogError("list-unsent-support-replies: HTTP {Status}", (int)response.StatusCode);
                return null;
            }
            var replies = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))?["replies"]?.AsArray();
            if (replies is null)
            {
                logger.LogError("list-unsent-support-replies: the answer names no replies");
                return null;
            }
            return replies.Select(r => (Account: r?["account"]?.GetValue<string>(), Reply: r?["reply_id"]?.GetValue<string>(), Posted: r?["posted_at"]?.GetValue<DateTime>().ToUniversalTime()))
                .Where(r => !string.IsNullOrWhiteSpace(r.Account) && !string.IsNullOrWhiteSpace(r.Reply))
                .Select(r => new SupportReplyToEmail(r.Account!, r.Reply!, r.Posted + SupportReplyToEmail.Within)).ToList();
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogError("list-unsent-support-replies: {Reason}", e.GetBaseException().Message);
            return null;
        }
    }

    /// <summary>The runs billed more than nothing whose cash is not drawn yet, newest end first; null when the read fails, never an empty list.</summary>
    public async Task<IReadOnlyList<RunToDraw>?> ListUndrawnRunsAsync(CancellationToken ct)
    {
        var url = $"{settings.BaasApiUrl.TrimEnd('/')}/api/best/tenants/{Uri.EscapeDataString(settings.PlatformTenantId)}/queries/list-undrawn-runs?limit={DueQueue.Page}";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("X-Api-Key", settings.BaasApiKey);
            using var response = await httpClientFactory.CreateClient(ClientName).SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogError("list-undrawn-runs: HTTP {Status}", (int)response.StatusCode);
                return null;
            }
            var runs = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))?["runs"]?.AsArray();
            if (runs is null)
            {
                logger.LogError("list-undrawn-runs: the answer names no runs");
                return null;
            }
            return runs.Select(r => (Order: r?["order"]?.GetValue<string>(), Account: r?["account"]?.GetValue<string>(), Amount: r?["amount"]?.GetValue<long>(),
                    Currency: r?["currency"]?.GetValue<string>(), Ended: r?["ended_at"]?.GetValue<DateTime>().ToUniversalTime()))
                .Where(r => !string.IsNullOrWhiteSpace(r.Order) && !string.IsNullOrWhiteSpace(r.Account) && r.Amount > 0 && !string.IsNullOrWhiteSpace(r.Currency) && r.Ended is not null)
                .Select(r => new RunToDraw(r.Account!, r.Order!, r.Amount!.Value, r.Currency!, r.Ended!.Value)).ToList();
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogError("list-undrawn-runs: {Reason}", e.GetBaseException().Message);
            return null;
        }
    }

    /// <summary>What is stored and expires, across every account, the first to expire first; null when the read fails, never an empty list.</summary>
    public async Task<IReadOnlyList<StoredToExpire>?> ListExpiringStorageAsync(CancellationToken ct)
    {
        var url = $"{settings.BaasApiUrl.TrimEnd('/')}/api/best/tenants/{Uri.EscapeDataString(settings.PlatformTenantId)}/queries/list-expiring-storage?limit={DueQueue.Page}";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("X-Api-Key", settings.BaasApiKey);
            using var response = await httpClientFactory.CreateClient(ClientName).SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogError("list-expiring-storage: HTTP {Status}", (int)response.StatusCode);
                return null;
            }
            var items = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))?["items"]?.AsArray();
            if (items is null)
            {
                logger.LogError("list-expiring-storage: the answer names no items");
                return null;
            }
            return items.Select(i => (Account: i?["account"]?.GetValue<string>(), Key: i?["key"]?.GetValue<string>(), Order: i?["order"]?.GetValue<string>(),
                    At: i?["expires_at"]?.GetValue<DateTime>().ToUniversalTime()))
                .Where(i => !string.IsNullOrWhiteSpace(i.Account) && string.IsNullOrWhiteSpace(i.Key) != string.IsNullOrWhiteSpace(i.Order) && i.At is not null)
                .Select(i => new StoredToExpire(i.Account!, string.IsNullOrWhiteSpace(i.Key) ? null : i.Key, string.IsNullOrWhiteSpace(i.Order) ? null : i.Order, i.At!.Value)).ToList();
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogError("list-expiring-storage: {Reason}", e.GetBaseException().Message);
            return null;
        }
    }

    /// <summary>The invitations still waiting whose email was neither sent nor refused; null when the read fails, never an empty list.</summary>
    public async Task<IReadOnlyList<InvitationToEmail>?> ListUnsentInvitationsAsync(CancellationToken ct)
    {
        var url = $"{settings.BaasApiUrl.TrimEnd('/')}/api/best/tenants/{Uri.EscapeDataString(settings.PlatformTenantId)}/queries/list-unsent-invitations";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("X-Api-Key", settings.BaasApiKey);
            using var response = await httpClientFactory.CreateClient(ClientName).SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogError("list-unsent-invitations: HTTP {Status}", (int)response.StatusCode);
                return null;
            }
            var invitations = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))?["invitations"]?.AsArray();
            if (invitations is null)
            {
                logger.LogError("list-unsent-invitations answered no invitations");
                return null;
            }
            return invitations.Select(i => (Workspace: i?["workspace_id"]?.GetValue<string>(), Invitation: i?["invitation_id"]?.GetValue<string>(), Expires: i?["expires_at"]?.GetValue<DateTime>().ToUniversalTime()))
                .Where(i => !string.IsNullOrWhiteSpace(i.Workspace) && !string.IsNullOrWhiteSpace(i.Invitation))
                .Select(i => new InvitationToEmail(i.Workspace!, i.Invitation!, i.Expires)).ToList();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError("list-unsent-invitations failed: {Message}", ex.GetBaseException().Message);
            return null;
        }
    }

    public async Task<bool> SendAsync(MarketCommand command, CancellationToken ct, string sender = Sender)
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
            request.Headers.Add("X-On-Behalf-Of", sender);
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
