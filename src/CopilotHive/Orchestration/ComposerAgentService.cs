using CopilotHive.Configuration;
using CopilotHive.Dashboard;
using CopilotHive.Git;
using CopilotHive.Security;
using CopilotHive.Services;

using Microsoft.Extensions.AI;

using SharpCoder;
using SharpCoder.Providers;
using SharpCoder.SubAgents;

using System.Text.Json;

namespace CopilotHive.Orchestration;

/// <summary>
/// Immutable normalized entry of the Composer's selectable model catalog: the trimmed model
/// name plus the context window scalar copied from the config entry. For the null-config seam
/// <see cref="ContextWindow"/> is always <c>null</c> (explicit rule — the startup catalog has
/// no context windows).
/// </summary>
internal readonly record struct CatalogEntry(string Name, int? ContextWindow);

/// <summary>
/// Immutable result of validating a model switch candidate against ONE catalog snapshot:
/// the caller's validated spelling, the caller-supplied reasoning effort, and the context
/// window resolved from the same snapshot (may be <c>null</c>/non-positive — applying the
/// conditional update rule is <see cref="ComposerAgentService.ApplyModelScalars"/>'s job).
/// </summary>
internal sealed record ValidatedModelSelection(string Model, ReasoningEffort ReasoningEffort, int? ContextWindow);

/// <summary>
/// Owns the Composer's LLM connection lifecycle: chat clients, the <see cref="CodingAgent"/>,
/// the persistent <see cref="AgentSession"/>, and the <see cref="AgentOptions"/> used to build them.
/// </summary>
internal sealed class ComposerAgentService(
    string? model,
    int maxContextTokens,
    int maxSteps,
    ReasoningEffort? configuredReasoningEffort,
    HiveConfigFile? hiveConfig,
    string systemPrompt,
    List<AITool> composerTools,
    IBrainRepoManager? repoManager,
    string stateDir,
    string? compactionModel,
    ILogger logger,
    Func<string, IChatClient>? chatClientFactory,
    LlmSessionRegistry? sessionRegistry,
    IReadOnlyList<string> startupAvailableModels,
    Action? onCompacting,
    Action<CompactionResult>? onCompacted,
    bool subAgentsEnabled,
    IReadOnlyList<ModelEntry> subAgentModels,
    string? additionalImagesRoot = null,
    ComposerUserState? userState = null,
    ComposerToolAuthorizationGate? toolAuthorizationGate = null,
    ProviderGate? providerGate = null) : IAsyncDisposable
{
    private string? _model = string.IsNullOrWhiteSpace(model) ? null : model;
    private int _maxContextTokens = maxContextTokens;
    private readonly int _maxSteps = maxSteps;
    /// <summary>
    /// The explicitly configured reasoning effort. Replaced by every explicit model switch.
    /// </summary>
    private ReasoningEffort? _configuredReasoningEffort = configuredReasoningEffort;

    /// <summary>The effective reasoning effort — always the configured value.</summary>
    private ReasoningEffort? _reasoningEffort = configuredReasoningEffort;
    private readonly HiveConfigFile? _hiveConfig = hiveConfig;
    private readonly string _systemPrompt = systemPrompt;
    private readonly List<AITool> _composerTools = composerTools;
    private readonly IBrainRepoManager? _repoManager = repoManager;
    private readonly string _stateDir = stateDir;
    private readonly string? _compactionModel = compactionModel;
    private readonly ILogger _logger = logger;
    private readonly Func<string, IChatClient>? _chatClientFactory = chatClientFactory;
    private readonly LlmSessionRegistry? _sessionRegistry = sessionRegistry;
    private readonly IReadOnlyList<string> _startupAvailableModels = startupAvailableModels;
    private readonly Action? _onCompacting = onCompacting;
    private readonly Action<CompactionResult>? _onCompacted = onCompacted;
    private readonly bool _subAgentsEnabled = subAgentsEnabled;
    private readonly string? _additionalImagesRoot = additionalImagesRoot;
    private readonly ComposerUserState? _userState = userState;

    /// <summary>
    /// The identity-bound provider gate (<c>null</c> for the legacy singleton and for direct test construction:
    /// unchanged behaviour). It is consulted at TWO levels, always BEFORE any teardown, token probe, client creation or
    /// network call, and each consultation re-reads the CURRENT stored account (never a construction-time principal):
    /// <list type="bullet">
    /// <item><b>Selection level</b> (<see cref="EnforceProviderGateAsync"/>): the primary model together with the
    /// explicit compaction model, at the very start of connect, first-selection and primary switch — so a denied
    /// operation touches nothing (no teardown, no scalar mutation, no publication).</item>
    /// <item><b>Per-client level</b> (<see cref="CreateClientAsync"/> / <see cref="CreateClient"/>): EVERY chat client this
    /// service creates — primary, compaction and every sub-agent model client — is gated for ITS OWN model at creation
    /// time. This is the single choke point: <see cref="CreateRawClient"/> (the only call into the chat-client factory)
    /// is reachable only through those two methods, so a denied identity can never obtain a Copilot-backed client even if
    /// its standing changed after the selection-level check.</item>
    /// </list>
    /// A denial surfaces as <see cref="ProviderNotEligibleException"/>.
    /// </summary>
    private readonly ProviderGate? _providerGate = providerGate;

    /// <summary>Selection-level gate: throws <see cref="ProviderNotEligibleException"/> when <paramref name="model"/> (plus the explicit compaction model) is not eligible.</summary>
    private async Task EnforceProviderGateAsync(string model, CancellationToken ct)
    {
        if (_providerGate is null) return;

        var eligibility = await _providerGate(model, _compactionModel, ct);
        if (!eligibility.IsAllowed)
            throw new ProviderNotEligibleException(eligibility.Reason);
    }

    /// <summary>
    /// OPERATION-LEVEL freshness gate for operations that invoke the model through the CACHED clients (a send / stream
    /// turn, a manual full or partial compaction). It re-reads the CURRENT stored account through the same
    /// <see cref="ProviderGate"/> (credential-free projection) and evaluates the runtime's ACTUAL primary together
    /// with its explicit compaction model, so a disabled or deleted account — or an identity that is no longer eligible
    /// — is denied BEFORE the cached client is invoked, with no client creation and no token probe. It is a no-op
    /// (no directory read, no denial) for an ungated service (legacy singleton / open mode / direct construction) and
    /// for a model-less shell. Deliberately NOT called on the "not connected" pre-admission refusals: only operations
    /// that would really invoke a model revalidate.
    /// </summary>
    /// <exception cref="ProviderNotEligibleException">The current account is not eligible to use this runtime's models.</exception>
    internal async Task EnforceOperationGateAsync(CancellationToken ct)
    {
        if (_providerGate is null || _model is not { } model) return;

        await EnforceProviderGateAsync(model, ct);
    }

    /// <summary>
    /// Per-client gate + creation. The gate is evaluated for exactly <paramref name="modelId"/> (as the client's primary
    /// model, no compaction) BEFORE the chat-client factory — and therefore any token probe or network call — runs.
    /// </summary>
    private async Task<IChatClient> CreateClientAsync(string modelId, CancellationToken ct)
    {
        if (_providerGate is not null)
        {
            var eligibility = await _providerGate(modelId, null, ct);
            if (!eligibility.IsAllowed)
                throw new ProviderNotEligibleException(eligibility.Reason);
        }

        return CreateRawClient(modelId);
    }

    /// <summary>
    /// Synchronous per-client gate + creation, for the sub-agent <c>ClientFactory</c> whose contract is synchronous.
    /// The (async) fresh account read is run on the thread pool and joined, so it can never deadlock on a captured
    /// synchronization context; an ungated service (legacy / direct construction) takes no extra work at all.
    /// </summary>
    private IChatClient CreateClient(string modelId)
    {
        if (_providerGate is not null)
        {
            var gate = _providerGate;
            var eligibility = Task.Run(() => gate(modelId, null, CancellationToken.None)).GetAwaiter().GetResult();
            if (!eligibility.IsAllowed)
                throw new ProviderNotEligibleException(eligibility.Reason);
        }

        return CreateRawClient(modelId);
    }

    /// <summary>The ONLY call into the chat-client factory. Never call it directly: use <see cref="CreateClientAsync"/> / <see cref="CreateClient"/>.</summary>
    private IChatClient CreateRawClient(string modelId) => (_chatClientFactory ?? ChatClientFactory.Create)(modelId);

    /// <summary>
    /// THIS runtime's tool-authorization boundary (the central
    /// <see cref="CopilotHive.Security.ComposerToolAuthorization"/> bound to the runtime's fixed identity),
    /// or <c>null</c> when the container supplied no security primitives. <c>null</c> is legitimate ONLY for
    /// the approved legacy exception (<c>userState == null</c>); identity-bound state without a gate is
    /// rejected here at construction, because that agent would be built with NO hook and every tool would run
    /// unguarded. The pair handed to SharpCoder's
    /// <see cref="AgentOptions.AuthorizeTool"/>/<see cref="AgentOptions.ToolAuthorizationCorrelationId"/> is
    /// captured ONCE per <see cref="CodingAgent"/> construction, so a recreated agent always captures the
    /// current pair. The gate itself caches nothing: every guarded call re-reads current stored state.
    /// </summary>
    private readonly ComposerToolAuthorizationGate? _toolAuthorizationGate = toolAuthorizationGate;

    /// <summary>
    /// Immutable construction-time snapshot of the sub-agent model catalog. Deliberately NOT read
    /// from <c>_hiveConfig</c>, which is a mutable singleton live-updated by config reloads — a
    /// reload must never desynchronise the already-appended sub-agent prompt section from the
    /// catalog handed to <see cref="SubAgentOptions"/>.
    /// </summary>
    private readonly IReadOnlyList<ModelEntry> _subAgentModels = subAgentModels;

    private IChatClient? _chatClient;
    private IChatClient? _compactionChatClient;
    private CodingAgent? _agent;
    private AgentSession _session = AgentSession.Create("composer");
    private AgentOptions? _agentOptions;

    /// <summary>
    /// Whether the current session was loaded from disk during <see cref="ConnectAsync"/>
    /// and the connection succeeded. False for fresh sessions or failed connections.
    /// </summary>
    private bool _sessionLoadedFromDisk;

    /// <summary>
    /// The actor-committed "ever connected" marker: set ONLY via <see cref="CommitConnectedOnce"/>
    /// from the actor's marker-commit path, which classifies a connection as a successful,
    /// non-late-cancelled connect (or first selection). NEVER reset — by reconnect, reset,
    /// teardown, disposal, or failure. Drives the actor's first-selection vs switch decision
    /// (the <c>ComposerSelectModelMessage</c> handler): marker-true
    /// selections switch normally (no session disk-load, no re-publication); marker-false
    /// selections run the full connect path.
    /// </summary>
    private bool _hasConnectedOnce;

    /// <summary>
    /// Channel-fed consumer holding the current sub-agent status snapshot. Created lazily when the
    /// agent is (re)created and torn down with the rest of the connection state.
    /// </summary>
    private SubAgentStateTracker? _subAgentTracker;

    /// <summary>
    /// Raised when a sub-agent starts or reaches a terminal state, carrying a defensive clone.
    /// Forwarded from <see cref="SubAgentStateTracker.OnSubAgentChanged"/>.
    /// </summary>
    public event Action<SubAgentInfo>? OnSubAgentChanged;

    /// <summary>
    /// Returns the current sub-agent entries (running first, then most recent terminal ones), or an
    /// empty list when no agent has been created yet.
    /// </summary>
    public IReadOnlyList<SubAgentInfo> GetSubAgents() => _subAgentTracker?.GetSubAgents() ?? [];

    /// <summary>
    /// Agent-level handler for <see cref="CodingAgent.SubAgentChanged"/>. Declared as a method (not
    /// a lambda) so the exact same delegate can be removed with <c>-=</c> on every teardown path.
    /// </summary>
    private void HandleSubAgentChanged(SubAgentInfo info) => _subAgentTracker?.Post(info);

    /// <summary>Re-raises the tracker's event to this service's subscribers.</summary>
    private void ForwardSubAgentChanged(SubAgentInfo info) => OnSubAgentChanged?.Invoke(info);

    /// <summary>
    /// Unsubscribes from and stops the current tracker, then clears the field so the panel reads as
    /// empty until a new agent creates a replacement. Idempotent: a no-op when no tracker exists, so
    /// the nested calls from <see cref="DisposeClientsAndClearStateAsync"/> cannot double-stop.
    /// </summary>
    private async Task StopAndClearTrackerAsync()
    {
        var tracker = _subAgentTracker;
        if (tracker is null)
            return;

        _subAgentTracker = null;

        tracker.OnSubAgentChanged -= ForwardSubAgentChanged;

        // StopAsync logs (and never rethrows) reader failures, so it cannot mask a disposal error.
        await tracker.StopAsync();
    }

    /// <summary>
    /// Invoked immediately before each <see cref="CodingAgent.DisposeAsync"/> call.
    /// If the hook throws, the exception is captured and rethrown (or aggregated with a
    /// disposal failure) after agent disposal completes.
    /// </summary>
    internal Action<CodingAgent>? OnAgentDisposing;

    /// <summary>The active chat client, or <c>null</c> when not connected.</summary>
    public IChatClient? ChatClient => _chatClient;

    /// <summary>The active coding agent, or <c>null</c> when not connected.</summary>
    public CodingAgent? Agent => _agent;

    /// <summary>The current persistent session (never <c>null</c>).</summary>
    public AgentSession Session => _session;

    /// <summary>The agent options used to build the current agent.</summary>
    /// <exception cref="InvalidOperationException">Thrown when the agent has not been created yet.</exception>
    public AgentOptions AgentOptions => _agentOptions
        ?? throw new InvalidOperationException("AgentOptions not yet created. Call ConnectAsync or RecreateAgentAsync first.");

    /// <summary>Whether both the chat client and the agent exist.</summary>
    public bool IsConnected => _chatClient is not null && _agent is not null;

    /// <summary>
    /// Whether the current session was loaded from disk during <see cref="ConnectAsync"/>
    /// and the connection succeeded. False for fresh sessions or failed connections.
    /// </summary>
    public bool SessionLoadedFromDisk => _sessionLoadedFromDisk;

    /// <summary>
    /// Whether the Composer has EVER connected successfully — an actor-classified
    /// successful, non-late-cancelled connection. Never reset by reconnect, reset,
    /// teardown, disposal, or failure. Read at message-handling time by the actor's
    /// selection handler to decide between first-connect and switch.
    /// </summary>
    internal bool HasConnectedOnce => _hasConnectedOnce;

    /// <summary>
    /// NARROW idempotent marker-commit: called ONLY from the actor's marker-commit path
    /// (the connect handler's success path and the first-selection success path) after an
    /// actor-classified successful, non-late-cancelled connection. Idempotent — committing
    /// twice is a no-op. NEVER resets the marker.
    /// </summary>
    internal void CommitConnectedOnce() => _hasConnectedOnce = true;

    /// <summary>The current model identifier, or <c>null</c> when no model is configured.</summary>
    public string? Model => _model;

    /// <summary>The current maximum context window in tokens.</summary>
    public int MaxContextTokens => _maxContextTokens;

    /// <summary>The maximum number of agent steps per run.</summary>
    public int MaxSteps => _maxSteps;

    /// <summary>The current reasoning effort, if any.</summary>
    public ReasoningEffort? ReasoningEffort => _reasoningEffort;

    /// <summary>
    /// Models the Composer can switch between at runtime. Reads the normalized catalog from
    /// <see cref="HiveConfigFile.GetComposerAvailableModels"/> when a config is present (sole
    /// authority — an empty global list yields an EMPTY catalog, never a fallback). When no
    /// config is present (direct test construction only), the constructor-provided startup
    /// catalog is used.
    /// </summary>
    public IReadOnlyList<string> AvailableModels =>
        _hiveConfig is not null
            ? _hiveConfig.GetComposerAvailableModels()
            : _startupAvailableModels;

    /// <summary>
    /// Captures ONE immutable snapshot of the Composer's selectable catalog: when
    /// <c>_hiveConfig</c> is non-null the catalog is read as ONE detached
    /// <see cref="HiveConfigFile.GetAvailableModelsSnapshot"/> deep copy (never the live
    /// <c>Models.AvailableModels</c> list, whose enumeration could observe a concurrent
    /// mutation by <see cref="HiveConfigFile.ReloadFrom(HiveConfigFile)"/> or the synchronized
    /// catalog APIs); when <c>_hiveConfig</c> is null the constructor-provided
    /// <c>_startupAvailableModels</c> is enumerated. Normalization (name trimmed,
    /// empty/whitespace names dropped, ordinal-ignore-case duplicates collapsed to the FIRST)
    /// and the immutable <see cref="CatalogEntry"/> projection (name and
    /// <c>ContextWindow</c> scalar copied together from the same captured entry — the context
    /// window is never resolved via a second per-entry lookup afterwards) run OUTSIDE the
    /// snapshot acquisition, on that detached capture. For the null-config seam
    /// <see cref="CatalogEntry.ContextWindow"/> is <c>null</c> for every entry (explicit rule).
    /// </summary>
    private IReadOnlyList<CatalogEntry> CaptureCatalogSnapshot()
    {
        if (_hiveConfig is not null)
        {
            var snapshot = _hiveConfig.GetAvailableModelsSnapshot();
            if (snapshot is null)
                return [];

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries = new List<CatalogEntry>(snapshot.Count);
            foreach (var entry in snapshot)
            {
                if (entry is null)
                    continue;
                var name = entry.Name?.Trim();
                if (string.IsNullOrEmpty(name))
                    continue;
                if (seen.Add(name))
                    entries.Add(new CatalogEntry(name, entry.ContextWindow));
            }

            return entries;
        }

        // Null-config seam: startup catalog, normalized, ContextWindow = null for every entry.
        var seenStartup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var startupEntries = new List<CatalogEntry>(_startupAvailableModels.Count);
        foreach (var model in _startupAvailableModels)
        {
            var name = model?.Trim();
            if (string.IsNullOrEmpty(name))
                continue;
            if (seenStartup.Add(name))
                startupEntries.Add(new CatalogEntry(name, null));
        }

        return startupEntries;
    }

    /// <summary>
    /// Validates <paramref name="newModel"/> against ONE catalog snapshot (membership is
    /// ordinal-ignore-case with NO input trimming — a whitespace-only/blank candidate fails
    /// membership exactly as today) and resolves the context window from the SAME snapshot.
    /// Never mutates state. On failure throws <see cref="ArgumentException"/> with the exact
    /// same type, message, and <see cref="ArgumentException.ParamName"/> as the switch did
    /// before this refactor.
    /// </summary>
    internal ValidatedModelSelection ValidateAvailableModel(string newModel, ReasoningEffort reasoningEffort)
    {
        var snapshot = CaptureCatalogSnapshot();

        var entry = snapshot.FirstOrDefault(
            e => string.Equals(e.Name, newModel, StringComparison.OrdinalIgnoreCase));
        if (entry.Name is null)
        {
            var available = string.Join(", ", snapshot.Select(e => e.Name));
            throw new ArgumentException(
                $"Model '{newModel}' is not available. Available models: {available}.",
                nameof(newModel));
        }

        return new ValidatedModelSelection(newModel, reasoningEffort, entry.ContextWindow);
    }

    /// <summary>
    /// Applies a validated model selection to the service state: assigns the model and the
    /// reasoning fields from the selection. NON-validating — the caller must have validated.
    /// The conditional <c>_maxContextTokens</c> update (only when the snapshot context window
    /// is positive/non-null) and its existing context-window log are preserved exactly.
    /// </summary>
    internal void ApplyModelScalars(ValidatedModelSelection selection)
    {
        _model = selection.Model;

        // The caller-supplied reasoning effort becomes the configured value — reasoning is
        // never derived from the model name.
        _configuredReasoningEffort = selection.ReasoningEffort;
        _reasoningEffort = _configuredReasoningEffort;

        var modelCtx = selection.ContextWindow;
        if (modelCtx.HasValue && modelCtx.Value > 0 && _maxContextTokens != modelCtx.Value)
        {
            _logger.LogInformation(
                "Updating Composer context window from {OldContextWindow} to {NewContextWindow} for model '{Model}'",
                _maxContextTokens, modelCtx.Value, selection.Model);
            _maxContextTokens = modelCtx.Value;
        }
    }

    private string GetSessionFilePath() => ComposerUserState.SessionFilePath(_stateDir, _userState);

    private string RegistryId => ComposerUserState.RegistryId(_userState);

    /// <summary>
    /// Disposes the old agent asynchronously, invoking <see cref="OnAgentDisposing"/> first.
    /// If the hook throws, the exception is captured — agent disposal is still attempted —
    /// and the captured exception is rethrown after disposal completes.
    /// <para>
    /// The sub-agent tracker is scoped to the agent it observes, so it is torn down here too:
    /// every agent replacement (reset, recreate, model switch, reconnect, dispose) routes through
    /// this method, which guarantees the panel is cleared and a stale snapshot can never survive
    /// into the next agent.
    /// </para>
    /// </summary>
    private async Task DisposeAgentAsync(CodingAgent? agent)
    {
        if (agent is null)
            return;

        // Detach before disposal so no late event can reach a tracker that is about to be dropped.
        agent.SubAgentChanged -= HandleSubAgentChanged;

        // Tear the tracker down with its agent: complete the writer, let the reader drain whatever
        // is already queued, then publish an empty snapshot. RecreateAgentAsync builds a fresh
        // tracker for the new agent.
        await StopAndClearTrackerAsync();

        Exception? hookEx = null;
        try
        {
            OnAgentDisposing?.Invoke(agent);
        }
        catch (Exception ex)
        {
            hookEx = ex;
        }

        try
        {
            await agent.DisposeAsync();
        }
        catch (Exception disposeEx)
        {
            if (hookEx is not null)
                throw new AggregateException(hookEx, disposeEx);
            throw;
        }

        if (hookEx is not null)
            throw hookEx;
    }

    /// <summary>
    /// Disposes the old agent first, then clears all connection state and disposes both clients.
    /// Agent disposal invokes <see cref="OnAgentDisposing"/>. Client disposal proceeds even if
    /// agent disposal throws. Both clients are attempted even if one throws; the same instance is
    /// disposed only once. Any disposal failure is re-thrown after cleanup completes.
    /// </summary>
    private async ValueTask DisposeClientsAndClearStateAsync()
    {
        var oldAgent = _agent;
        var main = _chatClient;
        var compaction = _compactionChatClient;

        // Clear state BEFORE disposal so no stale references survive a disposal failure.
        // _subAgentTracker is deliberately NOT cleared here — DisposeAgentAsync owns its teardown
        // and needs to read the field. The safety-net call below covers the agent-less case.
        _agent = null;
        _agentOptions = null;
        _chatClient = null;
        _compactionChatClient = null;

        Exception? agentEx = null;
        try
        {
            await DisposeAgentAsync(oldAgent);
        }
        catch (Exception ex)
        {
            agentEx = ex;
        }

        // Safety net: DisposeAgentAsync already stopped the tracker for a non-null agent, and
        // StopAndClearTrackerAsync is idempotent. This only does work when there was no agent to
        // dispose (or when agent disposal threw before reaching its own teardown).
        await StopAndClearTrackerAsync();

        // Clients are disposed even when agent disposal threw — the agent failure is captured
        // above and re-thrown (aggregated) only after all client disposals are attempted.
        Exception? clientEx = null;

        if (main is not null)
        {
            try
            {
                await DisposeClientAsync(main);
            }
            catch (Exception ex)
            {
                clientEx = ex;
            }
        }

        if (compaction is not null && !ReferenceEquals(compaction, main))
        {
            try
            {
                await DisposeClientAsync(compaction);
            }
            catch (Exception ex)
            {
                clientEx = clientEx is null ? ex : new AggregateException(clientEx, ex);
            }
        }

        // Aggregate failures — agent first, then client.
        if (agentEx is not null && clientEx is not null)
            throw new AggregateException(agentEx, clientEx);
        if (agentEx is not null)
            throw agentEx;
        if (clientEx is not null)
            throw clientEx;
    }

    /// <summary>
    /// Same as <see cref="DisposeClientsAndClearStateAsync"/> but swallows (and logs) agent and
    /// client disposal failures. Used on failure paths so the original exception is never masked.
    /// </summary>
    private async ValueTask SafeDisposeClientsAndClearStateAsync()
    {
        try
        {
            await DisposeClientsAndClearStateAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to dispose Composer chat clients during cleanup");
        }
    }

    private static async ValueTask DisposeClientAsync(IChatClient client)
    {
        if (client is IAsyncDisposable asyncDisposable)
            await asyncDisposable.DisposeAsync();
        else if (client is IDisposable disposable)
            disposable.Dispose();
    }

    /// <summary>
    /// Creates the chat clients and coding agent, loading any persisted session from disk.
    /// </summary>
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        // LITERALLY the first statement — before the log call below, before teardown, before
        // anything else fallible. Every operation in this method can throw (ILogger.Log is no
        // exception: a logger or provider may throw), and any throw exits ConnectAsync. If the
        // flag were still carrying `true` from a prior successful disk-loaded connection, a
        // failed reconnect would report a live loaded session that no longer exists. The flag
        // must only ever mean "session was loaded from disk AND this connection attempt
        // succeeded", so every invocation starts from `false` with nothing able to run first.
        _sessionLoadedFromDisk = false;

        // No-model guard: a Composer constructed without a configured model is a disconnected
        // shell. Connecting without a model is a configuration error, not a runtime fallback.
        if (_model is null)
            throw new InvalidOperationException("no model configured");

        // Non-null local established by the guard above — used for every downstream feed
        // (client creation, registry assignment) so the nullable field never reaches a
        // non-null DTO.
        var model = _model;

        // Identity-bound provider gate: BEFORE the log, the teardown and any client creation, so a denial
        // leaves the prior connection (if any) and every scalar untouched.
        await EnforceProviderGateAsync(model, ct);

        // PRE-TEARDOWN failure boundary: this log is the last fallible operation before the
        // old connection is torn down. If it throws, ConnectAsync exits with the prior
        // connection AND its registry entry PRESERVED — no rollback runs.
        _logger.LogInformation("Composer connecting with model '{Model}'…", model);

        try
        {
            // Reconnect: dispose old agent + clients. From this point on the prior connection
            // (if any) is GONE — every failure below must roll back the stale composer entry
            // so the registry matches the now-disconnected state.
            await DisposeClientsAndClearStateAsync();

            _chatClient = await CreateClientAsync(model, ct);
            if (!string.IsNullOrEmpty(_compactionModel))
                _compactionChatClient = await CreateClientAsync(_compactionModel, ct);

            // Original-admin legacy claim (no-op for legacy construction and for every identity that
            // cannot claim). A failure propagates OUT of ConnectAsync via the rollback below — it is
            // deliberately outside the session-load recovery, so a failed migration can never turn
            // into "start fresh".
            if (_userState is not null)
                await ComposerLegacyMigration.EnsureAsync(_stateDir, _userState, ct);

            var sessionFile = GetSessionFilePath();

            // Tracked locally and committed to the field only after EVERY step of ConnectAsync
            // has succeeded (see the end of this method). Assigning the field here instead
            // would let a later failure — RecreateAgentAsync, the registry update, or any step
            // added in future — return/throw with a `true` flag that no longer means
            // "connection succeeded".
            var loadedFromDisk = false;

            if (File.Exists(sessionFile))
            {
                try
                {
                    _session = await AgentSession.LoadAsync(sessionFile, ct);
                    loadedFromDisk = true;
                    _logger.LogInformation("Loaded Composer session with {Count} messages from {File}",
                        _session.MessageHistory.Count, sessionFile);
                }
                catch (Exception ex) when (ex is JsonException or FormatException or InvalidDataException)
                {
                    _logger.LogWarning(ex, "Composer session file {File} is corrupt — starting fresh", sessionFile);
                    _session = AgentSession.Create("composer");
                    loadedFromDisk = false;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                    or DirectoryNotFoundException or FileNotFoundException)
                {
                    _logger.LogWarning(ex, "Failed to read Composer session from {File} — keeping current session", sessionFile);
                    loadedFromDisk = false;
                }
            }

            await RecreateAgentAsync();

            // Final success log FIRST, then the registry publish: the entry is written only
            // once the connect truly succeeds. A throwing final log (or any earlier failure)
            // leaves NO entry — the publish-then-fail window is gone.
            _logger.LogInformation("Composer connected (model={Model}, contextWindow={ContextWindow})",
                model, _maxContextTokens);

            _sessionRegistry?.RegisterOrUpdate(new LlmSessionInfo
            {
                SessionId = RegistryId,
                SessionType = LlmSessionType.Composer,
                Model = model,
                Status = "idle",
                CurrentTokens = _session.EstimatedContextTokens,
                MaxTokens = _maxContextTokens,
                ReasoningEffort = _reasoningEffort,
            });

            // Commit last: reaching this point means the session was loaded from disk AND the
            // whole connection succeeded. Every earlier exit path leaves the field at the
            // `false` set at the top of the method.
            _sessionLoadedFromDisk = loadedFromDisk;
        }
        catch
        {
            // TEARDOWN-OR-LATER failure: the old connection is gone (teardown ran, or the
            // failure happened after it). Roll back the stale composer entry BEFORE any
            // fallible cleanup logging — a throwing logger must not skip the rollback, and
            // the original connection exception must not be masked.
            _sessionRegistry?.Unregister(RegistryId);

            try
            {
                await SafeDisposeClientsAndClearStateAsync();
            }
            catch
            {
                // SafeDisposeClientsAndClearStateAsync only throws when its own cleanup log
                // throws (disposal failures are already logged and swallowed inside). The
                // rollback already ran above — never let a cleanup-log failure mask the
                // original connection exception.
            }

            throw;
        }
    }

    /// <summary>
    /// Switches to a different model and reasoning effort, disposing the old clients and
    /// recreating the agent. The session is preserved.
    /// </summary>
    /// <param name="newModel">The model identifier to switch to.</param>
    /// <param name="reasoningEffort">
    /// The reasoning effort to run with. Required — reasoning is never derived from the model name
    /// and is never inherited implicitly from the previous selection.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="ArgumentException">Thrown when the model is not available.</exception>
    public async Task SwitchModelAsync(string newModel, ReasoningEffort reasoningEffort, CancellationToken ct = default)
    {
        // Validate BEFORE any teardown — an invalid model throws with no state touched.
        var selection = ValidateAvailableModel(newModel, reasoningEffort);

        await SwitchModelAsync(selection, ct);
    }

    /// <summary>
    /// Snapshot-accepting switch overload: performs teardown → <see cref="ApplyModelScalars"/>
    /// → create client/agent → registry publish — WITHOUT calling
    /// <see cref="ValidateAvailableModel"/> (the snapshot is already validated). Used by the
    /// actor's marker-true selection branch so exactly ONE validation happens per operation.
    /// Behavior matches the public switch's teardown→apply→create→register order.
    /// <para>
    /// Failure model. The COMMIT BOUNDARY is a successful client/agent creation:
    /// </para>
    /// <list type="bullet">
    /// <item><b>Pre-teardown</b> (opening log, <see cref="DisposeClientsAndClearStateAsync"/>):
    /// propagates with NO rollback — the scalars were never mutated.</item>
    /// <item><b>Pre-commit</b> (<see cref="ApplyModelScalars"/> or client/agent creation): the
    /// four mutated scalars (<c>_model</c>, <c>_configuredReasoningEffort</c>,
    /// <c>_reasoningEffort</c>, <c>_maxContextTokens</c>) are reverted to the pre-call snapshot
    /// FIRST, then the safe disposal runs (its disposal AND logging failures are swallowed), and
    /// finally the ORIGINAL apply/creation exception is rethrown — a cleanup or logging failure
    /// must never mask it nor skip the revert. The session instance is preserved.</item>
    /// <item><b>Post-commit</b> (registry publish, final success log): each is INDEPENDENTLY
    /// best-effort — a publish fault does not skip the final log, and neither surfaces as a
    /// switch failure.</item>
    /// </list>
    /// </summary>
    /// <param name="selection">The already-validated model selection to apply.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task SwitchModelAsync(ValidatedModelSelection selection, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        // Identity-bound provider gate: BEFORE the snapshot, the log and the teardown — a denied switch touches nothing.
        await EnforceProviderGateAsync(selection.Model, ct);

        // PRE-CALL SCALAR SNAPSHOT: the four scalars the switch mutates, captured BEFORE the
        // opening log and the teardown so a PRE-COMMIT failure (apply or client/agent creation)
        // can restore them exactly. _session is deliberately NOT captured — a failed switch
        // never replaces the session instance, so there is nothing to restore.
        var previousModel = _model;
        var previousConfiguredReasoningEffort = _configuredReasoningEffort;
        var previousReasoningEffort = _reasoningEffort;
        var previousMaxContextTokens = _maxContextTokens;

        // PRE-TEARDOWN failure boundary: if this log (or the teardown below) throws, the switch
        // exits with NO rollback — the old scalars were never mutated, so restoring them would
        // be meaningless work on values that already hold.
        _logger.LogInformation(
            "Switching Composer model from '{OldModel}' to '{NewModel}' (reasoning={Reasoning})",
            _model, selection.Model, ReasoningEffortConverter.Format(selection.ReasoningEffort));

        // Model switch: dispose old agent + clients before creating new ones.
        await DisposeClientsAndClearStateAsync();

        try
        {
            // Apply the validated scalars AFTER teardown — model, reasoning, and the conditional
            // context-window update (with its existing log) come from the ONE captured snapshot.
            // A failure here (e.g. the context-window log throws) leaves PARTIALLY mutated
            // scalars, which the catch below reverts wholesale.
            ApplyModelScalars(selection);

            _chatClient = await CreateClientAsync(selection.Model, ct);
            if (!string.IsNullOrEmpty(_compactionModel))
                _compactionChatClient = await CreateClientAsync(_compactionModel, ct);

            // Session is preserved — do NOT reload from file.
            await RecreateAgentAsync();
        }
        catch
        {
            // PRE-COMMIT failure (apply OR client/agent creation). The commit boundary is a
            // successful client/agent creation, so nothing here is committed: restore the four
            // scalars FIRST — before any fallible cleanup — so neither a disposal failure nor a
            // throwing cleanup logger can skip the rollback.
            _model = previousModel;
            _configuredReasoningEffort = previousConfiguredReasoningEffort;
            _reasoningEffort = previousReasoningEffort;
            _maxContextTokens = previousMaxContextTokens;

            try
            {
                // Safe cleanup swallows (and logs) disposal failures.
                await SafeDisposeClientsAndClearStateAsync();
            }
            catch
            {
                // SafeDisposeClientsAndClearStateAsync only throws when its OWN cleanup log
                // throws. The rollback already ran above — a cleanup/logging failure must NEVER
                // mask the original pre-commit exception, which is the authoritative one.
            }

            throw;
        }

        // ── POST-COMMIT: the switch has succeeded. Everything below is INDEPENDENTLY
        // best-effort — a failure in one step must neither skip the other nor turn a committed
        // switch into a reported failure. ──

        try
        {
            _sessionRegistry?.RegisterOrUpdate(new LlmSessionInfo
            {
                SessionId = RegistryId,
                SessionType = LlmSessionType.Composer,
                Model = selection.Model,
                Status = "idle",
                CurrentTokens = _session.EstimatedContextTokens,
                MaxTokens = _maxContextTokens,
                ReasoningEffort = _reasoningEffort,
            });
        }
        catch
        {
            // Publish failure is swallowed: the connection is live and committed. The final log
            // below still runs.
        }

        try
        {
            _logger.LogInformation("Composer switched to model '{Model}'", _model);
        }
        catch
        {
            // A throwing logger must never surface as a switch failure.
        }
    }

    /// <summary>
    /// First-selection connect on a disconnected shell: validates the selection ONCE, applies
    /// the caller-spelled scalars, fires <paramref name="onValidatedAboutToConnect"/> (the
    /// actor's publication boundary), then runs the FULL <see cref="ConnectAsync"/> — including
    /// the persisted-session disk-load — for the applied model. Ordered steps:
    /// <list type="number">
    /// <item><see cref="ValidateAvailableModel"/> ONCE (one snapshot) → a
    /// <see cref="ValidatedModelSelection"/>.</item>
    /// <item>Cancellation checkpoint AFTER validation and BEFORE any scalar mutation/callback —
    /// a pre-cancelled request neither mutates nor publishes.</item>
    /// <item><see cref="ApplyModelScalars"/> (caller-spelled). A failure here is PRE-CONNECT
    /// partial scalar mutation with NO publication — accepted as-is (the shell stays
    /// disconnected; no client exists).</item>
    /// <item>Invoke <paramref name="onValidatedAboutToConnect"/>.</item>
    /// <item>Run <see cref="ConnectAsync"/> for the applied caller-spelled model.</item>
    /// </list>
    /// </summary>
    internal async Task ConnectFirstSelectionAsync(
        string newModel,
        ReasoningEffort reasoningEffort,
        Action onValidatedAboutToConnect,
        CancellationToken ct = default)
    {
        // 1. Validate ONCE (one snapshot) → a ValidatedModelSelection.
        var selection = ValidateAvailableModel(newModel, reasoningEffort);

        // 1b. Identity-bound provider gate: a denied first selection mutates nothing and publishes nothing
        //     (it fails BEFORE the publication boundary), so the shell stays disconnected and no stale
        //     connected/loaded state is cached.
        await EnforceProviderGateAsync(selection.Model, ct);

        // 2. Cancellation checkpoint AFTER validation and BEFORE any scalar mutation/callback.
        ct.ThrowIfCancellationRequested();

        // 3. Apply the caller-spelled scalars. A failure here is PRE-CONNECT partial scalar
        //    mutation with NO publication — accepted as-is (the shell stays disconnected).
        ApplyModelScalars(selection);

        // 4. Invoke the callback — the publication boundary: AT/AFTER this point the actor
        //    follows the connect publication protocol (preliminary false, then final state).
        onValidatedAboutToConnect();

        // 5. Run the full connect path for the applied caller-spelled model (incl. disk-load).
        await ConnectAsync(ct);
    }

    /// <summary>Rebuilds <see cref="AgentOptions"/> and the <see cref="CodingAgent"/>. Preserves the session.</summary>
    /// <exception cref="InvalidOperationException">Thrown when no chat client exists.</exception>
    public async Task RecreateAgentAsync()
    {
        if (_chatClient is null)
            throw new InvalidOperationException("Composer not connected");

        // IDENTITY-BOUND AUTHORIZATION IS MANDATORY: refuse to build an agent for per-user state with no
        // authorization gate, which would register NO SharpCoder hook and let every tool run unguarded.
        // A null gate is legitimate only for the approved legacy exception (userState == null).
        if (_userState is not null && _toolAuthorizationGate is null)
        {
            throw new InvalidOperationException(
                $"The Composer agent service for account {_userState.UserId} requires a tool-authorization gate: " +
                "no authorization boundary was configured, so its tools would run unguarded.");
        }

        // Agent-only replacement: client retained, only the old agent is disposed.
        // Non-failure path: disposal failure MAY propagate.
        var oldAgent = _agent;
        _agent = null;
        _agentOptions = null;
        await DisposeAgentAsync(oldAgent);

        var workDir = _repoManager?.WorkDirectory ?? _stateDir;

        _agentOptions = new AgentOptions
        {
            WorkDirectory = workDir,
            MaxSteps = _maxSteps,
            EnableBash = false,
            EnableFileOps = _repoManager is not null,
            EnableFileWrites = false,
            EnableSkills = false,
            SystemPrompt = _systemPrompt,
            CustomTools = _composerTools,
            MaxContextTokens = _maxContextTokens,
            EnableAutoCompaction = true,
            // 0.24.0 changed compaction from a fixed ten-message tail to a 16,000-token
            // tail with a two-message floor. Keep CopilotHive's existing ten-message cutover.
            CompactionRetainRecent = 10,
            CompactionRetainTokens = 0,
            AutoLoadWorkspaceInstructions = false,
            ReasoningEffort = _reasoningEffort,
            ShowToolCallsInStream = true,
            Logger = _logger,
            CompactionClient = !string.IsNullOrEmpty(_compactionModel) ? _compactionChatClient : null,
            CompactionMaxTokens = !string.IsNullOrEmpty(_compactionModel)
                ? _hiveConfig?.TryGetContextWindowForModel(_compactionModel)
                : null,
            OnCompacting = () => _onCompacting?.Invoke(),
            OnCompacted = r =>
            {
                _logger.LogInformation(
                    "Composer context compaction: {TokensBefore} → {TokensAfter} tokens ({ReductionPercent}% reduction)",
                    r.TokensBefore, r.TokensAfter, r.ReductionPercent);
                _onCompacted?.Invoke(r);
            },
            SubAgents = BuildSubAgentOptions(),
            // The delivered SharpCoder boundary: called for EVERY locally invokable tool (custom Composer
            // tools, the built-in read tools, the four sub-agent tools) immediately before it can produce
            // a side effect. Both members are captured together once at CodingAgent construction and stay
            // fixed for that agent's lifetime; the gate itself re-reads current stored state per call, so a
            // demote/promote/disable between calls takes effect on the next call.
            AuthorizeTool = _toolAuthorizationGate is null ? null : _toolAuthorizationGate.AuthorizeToolAsync,
            ToolAuthorizationCorrelationId = _toolAuthorizationGate?.CorrelationId,
        };

        _agent = new CodingAgent(_chatClient, _agentOptions);

        // A fresh tracker per agent: DisposeAgentAsync stopped and cleared the previous one, so the
        // new agent always starts from an empty snapshot and stale entries can never linger.
        var tracker = new SubAgentStateTracker(_logger);
        tracker.OnSubAgentChanged += ForwardSubAgentChanged;
        _subAgentTracker = tracker;
        await tracker.StartAsync();

        // Subscribe only once the tracker is live so the first Running event cannot be dropped.
        // CodingAgent wires SubAgentChanged through its lazily-created SubAgentManager, so the
        // subscription is valid from construction and no early sub-agent start is missed.
        _agent.SubAgentChanged += HandleSubAgentChanged;

        _logger.LogDebug("Composer CodingAgent created with WorkDirectory={WorkDir}, FileOps={FileOps}",
            workDir, _repoManager is not null);
    }

    /// <summary>
    /// Builds sub-agent options when enabled, or <c>null</c> when disabled.
    /// Sub-sessions inherit the parent's reasoning effort — reasoning suffixes are NOT applied
    /// to the catalog model identifiers.
    /// </summary>
    private SubAgentOptions? BuildSubAgentOptions()
    {
        if (!_subAgentsEnabled || _repoManager is null)
            return null;

        // Construction-time snapshot, NOT the mutable _hiveConfig.
        if (_subAgentModels is null || _subAgentModels.Count == 0)
            return null;

        var options = new SubAgentOptions
        {
            MaxConcurrentSubAgents = 4,
            DefaultTimeout = TimeSpan.FromMinutes(5),
            MaxTimeout = TimeSpan.FromMinutes(15),
            ClientFactory = modelId => CreateClient(modelId),
            DefaultClient = null,
            // Sub-agents are read-only: no bash, no writes, no skills.
            DefaultEnableBash = false,
            DefaultEnableFileOps = true,
            DefaultEnableFileWrites = false,
            DefaultEnableSkills = false,
            AdditionalImagesRoot = _additionalImagesRoot,
        };

        foreach (var entry in _subAgentModels)
        {
            var autoDescription = entry.ContextWindow is int cw ? $"Configured model, {cw / 1000}K context window" : "Configured model";
            options.AvailableModels.Add(new SubAgentModelInfo(
                entry.Name,
                !string.IsNullOrWhiteSpace(entry.Description) ? entry.Description : autoDescription,
                entry.ContextWindow,
                supportsVision: entry.SupportsVision ?? false));
        }

        return options;
    }

    /// <summary>Replaces the session with a fresh one and rebuilds the agent.</summary>
    /// <exception cref="InvalidOperationException">Thrown when no chat client exists.</exception>
    public async Task ResetSessionAsync()
    {
        if (_chatClient is null)
            throw new InvalidOperationException("Composer not connected");

        // Agent-only replacement: client retained, only the old agent is disposed.
        // Non-failure path: disposal failure MAY propagate.
        var oldAgent = _agent;
        _agent = null;
        _agentOptions = null;
        await DisposeAgentAsync(oldAgent);

        _session = AgentSession.Create("composer");
        _sessionLoadedFromDisk = false;

        // _agent is already null, so RecreateAgentAsync's own disposal step is a no-op; it
        // simply builds the new agent over the freshly created session.
        await RecreateAgentAsync();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // Shutdown: dispose agent first, then clients.
        // Non-failure path: disposal failure MAY propagate.
        await DisposeClientsAndClearStateAsync();
    }
}
