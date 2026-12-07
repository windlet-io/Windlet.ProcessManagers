namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// market-pm's settings, the <c>ProcessManager</c> section (from the environment as <c>ProcessManager__BaasApiKey</c> and so
/// on): where the platform API is and its credential, the event store and the broker it listens to, the bounds the market
/// keeps, and the switch that lets it send.
/// </summary>
public sealed class MarketPmSettings
{
    public string BaasApiUrl { get; set; } = string.Empty;
    /// <summary>The platform's own credential (Windlet.Api's <c>PlatformApiKey</c>): from the environment, never a file.</summary>
    public string BaasApiKey { get; set; } = string.Empty;
    /// <summary>The platform's tenant, where get-market-board is served.</summary>
    public string PlatformTenantId { get; set; } = "platform-001";
    /// <summary>
    /// The KurrentDB connection string, for the live subscription to the market's streams only: the flat <c>EVENTSTORE_LINK</c>
    /// every Windlet component is given, from the environment (the testbed's local KurrentDB in the Development settings, as
    /// every Windlet component has it).
    /// </summary>
    public string EventStoreLink { get; set; } = string.Empty;
    /// <summary>
    /// The RabbitMQ connection string, for market-pm's own live queue on the readings exchange only: the flat <c>BUS_LINK</c>
    /// every Windlet component is given, from the environment (the testbed's local broker in the Development settings).
    /// </summary>
    public string BusLink { get; set; } = string.Empty;
    /// <summary>Windlet.Api's fan-out exchange of the nodes' readings and the edge's pulse.</summary>
    public string ReadingsExchange { get; set; } = "windlet-readings";
    /// <summary>How long after its subscription is confirmed it reads the board: what happened just before reaches the board, the read model, a moment late.</summary>
    public int AlignSettleSeconds { get; set; } = 2;
    /// <summary>How long after the alignment it reads the board once more, in place of the first, for what the read model had not caught up with then.</summary>
    public int AlignAgainSeconds { get; set; } = 15;
    /// <summary>How long a node may go unheard before it is lost; how recent its readings must be to bring it up.</summary>
    public int NodeSilenceSeconds { get; set; } = 90;
    /// <summary>How long a node has to confirm a stop before the market ends the job itself.</summary>
    public int StopGraceSeconds { get; set; } = 30;
    /// <summary>How long an order that names no DeadlineSeconds waits for a node before it fails.</summary>
    public int QueueWaitSeconds { get; set; } = 900;
    /// <summary>How old the edge's pulse may be and still say the readings reach market-pm.</summary>
    public int PulseFreshSeconds { get; set; } = 30;
    /// <summary>How long a command sent is not sent again, and a device placed on stays held, while its event has not arrived.</summary>
    public int ResendSeconds { get; set; } = 30;
    /// <summary>How long one call to the API may take, a read's retries included: above the API's SettleSeconds (20), since a command
    /// the API confirms in the store (fail-job-output) answers only once it is folded or that bound has passed (Windlet.Ui#187).</summary>
    public int CallSeconds { get; set; } = 25;
    /// <summary>How long a command the API did not take waits before it is sent again.</summary>
    public int RetrySeconds { get; set; } = 5;
    /// <summary>Off: it decides, logs what it would send, and sends nothing. On only at cut-over.</summary>
    public bool DispatchEnabled { get; set; } = false;
    /// <summary>Off: invitation-pm and support-email-pm read and send nothing. On once the platform has its sending domain and key.</summary>
    public bool InvitationEmailsEnabled { get; set; } = false;
    /// <summary>The most different invitations emailed in a day: a flood waits for the next day.</summary>
    public int InvitationEmailsPerDay { get; set; } = 200;
    /// <summary>The most different answers emailed in a day: a flood waits for the next day.</summary>
    public int SupportEmailsPerDay { get; set; } = 200;
    /// <summary>Off: funding-pm reads and sends nothing, and no order's cash is drawn. On once the platform draws cash for what it meters (Windlet.Ui#96).</summary>
    public bool FundingDrawsEnabled { get; set; } = false;
    /// <summary>The most different runs drawn for in a day: a flood of draws waits for the next day, told once.</summary>
    public int FundingDrawsPerDay { get; set; } = 10_000;
    /// <summary>Off: expiry-pm reads and sends nothing, and nothing stored expires. On once the platform deletes what is kept past its storage.keep_days (Windlet.Ui#248).</summary>
    public bool ExpiryEnabled { get; set; } = false;
    /// <summary>The most different items expired in a day: a flood waits for the next day, told once.</summary>
    public int ExpiriesPerDay { get; set; } = 10_000;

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
        if (string.IsNullOrWhiteSpace(EventStoreLink)) problems.Add("EVENTSTORE_LINK is not set");
        if (string.IsNullOrWhiteSpace(BusLink)) problems.Add("BUS_LINK is not set");
        if (string.IsNullOrWhiteSpace(ReadingsExchange)) problems.Add("ProcessManager:ReadingsExchange is empty");
        if (AlignSettleSeconds < 0) problems.Add("ProcessManager:AlignSettleSeconds must not be negative");
        foreach (var (name, value) in new[]
                 {
                     ("AlignAgainSeconds", AlignAgainSeconds), ("NodeSilenceSeconds", NodeSilenceSeconds), ("StopGraceSeconds", StopGraceSeconds),
                     ("QueueWaitSeconds", QueueWaitSeconds), ("PulseFreshSeconds", PulseFreshSeconds), ("ResendSeconds", ResendSeconds),
                     ("RetrySeconds", RetrySeconds), ("CallSeconds", CallSeconds)
                 })
            if (value < 1) problems.Add($"ProcessManager:{name} must be at least 1");
        if (InvitationEmailsEnabled && InvitationEmailsPerDay < 1) problems.Add("ProcessManager:InvitationEmailsPerDay must be at least 1");
        if (InvitationEmailsEnabled && SupportEmailsPerDay < 1) problems.Add("ProcessManager:SupportEmailsPerDay must be at least 1");
        if (FundingDrawsEnabled && FundingDrawsPerDay < 1) problems.Add("ProcessManager:FundingDrawsPerDay must be at least 1");
        if (ExpiryEnabled && ExpiriesPerDay < 1) problems.Add("ProcessManager:ExpiriesPerDay must be at least 1");
        return problems;
    }
}
