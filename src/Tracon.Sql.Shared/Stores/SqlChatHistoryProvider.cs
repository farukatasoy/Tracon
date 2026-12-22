using System.Data.Common;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Microsoft Agent Framework chat history provider that stores history in the SQL database.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This provider's instance is shared across all sessions.</strong> This is
/// Microsoft Agent Framework's explicit warning: the provider is attached to the agent
/// and the same instance is used by every session. Nothing session-specific may
/// therefore be kept as a field. The conversation id is carried in the session's own
/// state via <see cref="ProviderSessionState{TState}"/>; the provider holds only the
/// data source reference.
/// </para>
/// <para>
/// Messages are stored in order in the <c>conversation_items</c> table. Keeping history
/// in a separate table instead of inside the session state gives two benefits: the
/// session row stays small and history can be queried with SQL.
/// </para>
/// </remarks>
internal sealed class SqlChatHistoryProvider : ChatHistoryProvider
{
    /// <summary>
    /// The state key under which the conversation id is stored in the session.
    /// </summary>
    /// <remarks>
    /// This value is <strong>stable</strong>; changing it breaks the history of existing
    /// sessions. The key is shared with <see cref="TraconSessionStateKeys.ChatHistory"/>:
    /// conversation branching reads the same state and writes it into the new session.
    /// </remarks>
    public const string SessionStateKey = TraconSessionStateKeys.ChatHistory;

    private readonly SqlStoreContext _context;
    private readonly SqlQueriesBase _sql;
    private readonly ITenantContext _tenantContext;
    private readonly ProviderSessionState<ChatHistoryState> _sessionState;

    /// <summary>Creates a new chat history provider.</summary>
    /// <param name="context">The store context.</param>
    /// <param name="tenantContext">The tenant context.</param>
    /// <exception cref="ArgumentNullException">One of the dependencies is <see langword="null"/>.</exception>
    public SqlChatHistoryProvider(
        SqlStoreContext context,
        ITenantContext tenantContext)
        : base(
            provideOutputMessageFilter: null,
            storeInputRequestMessageFilter: null,
            storeInputResponseMessageFilter: null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tenantContext);

        _context = context;
        _sql = context.Sql;
        _tenantContext = tenantContext;

        TraconHistoryProviders.Register(this);

        _sessionState = new ProviderSessionState<ChatHistoryState>(
            stateInitializer: static _ => new ChatHistoryState { ConversationId = TraconId.NewId() },
            stateKey: SessionStateKey,
            jsonSerializerOptions: TraconJsonContext.Default.Options);
    }

    /// <summary>The gateway for provider-specific behavior.</summary>
    private SqlDialect Dialect => _context.Dialect;

    /// <inheritdoc />
    public override IReadOnlyList<string> StateKeys => [SessionStateKey];

    /// <inheritdoc />
    protected override async ValueTask<IEnumerable<ChatMessage>> ProvideChatHistoryAsync(
        InvokingContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var conversationId = GetConversationId(context.Session);

        var messages = await _context.ExecuteStatementAsync(
            _sql.SelectConversationItems,
            command =>
            {
                DbHelpers.Add(command, "conversation_id", conversationId);
                DbHelpers.AddTenant(command, _tenantContext.TenantId);
            },
            (command, token) => DbHelpers.ReadListAsync(command, reader => ProtectedValue.Read(_context, reader.GetString(0))!, token),
            cancellationToken)
            .ConfigureAwait(false);

        var history = new List<ChatMessage>(messages.Count);

        foreach (var json in messages)
        {
            if (JsonSerializer.Deserialize(json, TraconJsonContext.Default.ChatMessage) is { } message)
            {
                // The framework stamps every read message as history; the origin of a context provider's message is kept
                // as a mark first (rows written before the mark existed still carry the source).
                history.Add(ContextMessageOrigin.Mark(message));
            }
        }

        return history;
    }

    /// <inheritdoc />
    protected override async ValueTask StoreChatHistoryAsync(
        InvokedContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var messages = context.RequestMessages.Select(ContextMessageOrigin.Mark).ToList();

        if (context.ResponseMessages is { } responses)
        {
            // A turn whose answer asks for input Tracon cannot carry is refused by the run: nothing of it is kept.
            // Tracon's own model clients refuse it before this; an agent built on another client reaches here.
            if (UnsupportedInputRequests.Find(responses) is not null)
            {
                return;
            }

            messages.AddRange(responses);
        }

        if (messages.Count == 0)
        {
            return;
        }

        var conversationId = GetConversationId(context.Session);
        var agentName = context.Agent.Name ?? context.Agent.Id;
        var now = DateTimeOffset.UtcNow;

        await _context.ExecuteInTransactionAsync(
            async (connection, transaction) =>
            {
                // The upsert locks the conversation row; a second transaction
                // writing to the same conversation concurrently waits for this
                // transaction to finish before it can read the sequence number.
                var upsert = _context.CreateCommand(_sql.UpsertConversation, connection, transaction);

                DbHelpers.Add(upsert, "id", conversationId);
                DbHelpers.AddTenant(upsert, _tenantContext.TenantId);
                DbHelpers.Add(upsert, "agent_name", agentName);
                Dialect.AddTimestamp(upsert, "now", now);

                await DbHelpers.ExecuteAsync(upsert, cancellationToken).ConfigureAwait(false);

                var nextSequenceCommand = _context.CreateCommand(_sql.SelectNextConversationSequence, connection, transaction);

                DbHelpers.Add(nextSequenceCommand, "conversation_id", conversationId);

                var scalar = await DbHelpers
                    .ExecuteScalarAsync(nextSequenceCommand, cancellationToken)
                    .ConfigureAwait(false);

                var sequence = scalar as long? ?? 0L;

                foreach (var message in messages)
                {
                    var insert = _context.CreateCommand(_sql.InsertConversationItem, connection, transaction);

                    DbHelpers.Add(insert, "id", TraconId.NewId());
                    DbHelpers.Add(insert, "conversation_id", conversationId);
                    DbHelpers.Add(insert, "seq", sequence++);
                    // `json`, not `jsonb`: ChatMessage contents are polymorphic and
                    // the `$type` discriminator must be the object's first property.
                    Dialect.AddJson(
                        insert,
                        "item",
                        ProtectedValue.Write(
                            _context,
                            ProtectedColumn.ConversationItem,
                            JsonSerializer.Serialize(message, TraconJsonContext.Default.ChatMessage)));
                    Dialect.AddTimestamp(insert, "created_at", now);

                    await DbHelpers.ExecuteAsync(insert, cancellationToken).ConfigureAwait(false);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the session's conversation id, generating and writing it to the session if absent.
    /// </summary>
    /// <remarks>
    /// The state is written back on every access. This way the id persists once the
    /// session is serialized, and a restored session continues the same conversation.
    /// </remarks>
    private Guid GetConversationId(AgentSession? session)
    {
        if (session is null)
        {
            throw new TraconException(
                "Chat history cannot be stored without a session. " +
                "Provide an AgentSession when running the agent.");
        }

        var state = _sessionState.GetOrInitializeState(session);
        _sessionState.SaveState(session, state);

        return state.ConversationId;
    }
}
