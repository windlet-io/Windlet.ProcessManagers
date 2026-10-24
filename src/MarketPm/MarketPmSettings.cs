namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// market-pm's settings, the <c>ProcessManager</c> section (from the environment as <c>ProcessManager__BaasApiKey</c> and so
/// on): where the platform API is and its credential, the bounds the market keeps, and the switch that lets it send.
/// </summary>
public sealed class MarketPmSettings
{
    public string BaasApiUrl { get; set; } = string.Empty;
    /// <summary>The platform's own credential (Windlet.Api's <c>PlatformApiKey</c>): from the environment, never a file.</summary>
    public string BaasApiKey { get; set; } = string.Empty;
    /// <summary>The platform's tenant, where get-market-board is served.</summary>
    public string PlatformTenantId { get; set; } = "platform-001";
    public int TickSeconds { get; set; } = 2;
    /// <summary>How long a node may go unheard before it is lost; how recent its readings must be to bring it up.</summary>
    public int NodeSilenceSeconds { get; set; } = 90;
    /// <summary>How long a node has to confirm a stop before the market ends the job itself.</summary>
    public int StopGraceSeconds { get; set; } = 30;
    /// <summary>How long an order that names no DeadlineSeconds waits for a node before it fails.</summary>
    public int QueueWaitSeconds { get; set; } = 900;
    /// <summary>How old the telemetry's pulse may be and still say the readings are current.</summary>
    public int PulseFreshSeconds { get; set; } = 30;
    /// <summary>How long a command sent is not sent again, and a device placed on stays held, while the board does not show it yet.</summary>
    public int ResendSeconds { get; set; } = 30;
    /// <summary>Off: it reads and decides, logs what it would send, and sends nothing. On only at cut-over.</summary>
    public bool DispatchEnabled { get; set; } = false;

    public MarketRules Rules => new(
        TimeSpan.FromSeconds(NodeSilenceSeconds), TimeSpan.FromSeconds(StopGraceSeconds), TimeSpan.FromSeconds(QueueWaitSeconds),
        TimeSpan.FromSeconds(PulseFreshSeconds));

    /// <summary>What is missing or out of range; the host refuses to start while any is.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (!Uri.TryCreate(BaasApiUrl, UriKind.Absolute, out _)) problems.Add("ProcessManager:BaasApiUrl is not an absolute URL");
        if (string.IsNullOrWhiteSpace(BaasApiKey)) problems.Add("ProcessManager:BaasApiKey is not set");
        if (string.IsNullOrWhiteSpace(PlatformTenantId)) problems.Add("ProcessManager:PlatformTenantId is empty");
        foreach (var (name, value) in new[]
                 {
                     ("TickSeconds", TickSeconds), ("NodeSilenceSeconds", NodeSilenceSeconds), ("StopGraceSeconds", StopGraceSeconds),
                     ("QueueWaitSeconds", QueueWaitSeconds), ("PulseFreshSeconds", PulseFreshSeconds), ("ResendSeconds", ResendSeconds)
                 })
            if (value < 1) problems.Add($"ProcessManager:{name} must be at least 1");
        return problems;
    }
}
