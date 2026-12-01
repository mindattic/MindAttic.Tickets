namespace MindAttic.Tickets.Data;

public sealed partial class TicketsDb
{
    /// <summary>
    /// Binds <paramref name="id"/> to <paramref name="agent"/> (M.TIX-T625): a CLI's own name, so the queue and allocation
    /// never hand it to a different agent, and no other CLI closes it. Rebinding an already-scoped ticket to a different
    /// agent replaces it; recorded in its history either way. Scoping is current state, not kept once a ticket closes.
    /// </summary>
    public void SetScope(string id, string agent)
    {
        if (string.IsNullOrWhiteSpace(agent)) throw new ArgumentException("An agent name is required.", nameof(agent));
        var who = agent.Trim();
        InWrite(() =>
        {
            var t = RequireTicket(id);
            var old = Scope(t.Id);
            if (string.Equals(old, who, StringComparison.OrdinalIgnoreCase)) return;
            Exec(server is null
                    ? "INSERT INTO ticket_scope (ticket_id, agent, since) VALUES ($id, $a, strftime('%Y-%m-%dT%H:%M:%SZ', 'now')) " +
                      "ON CONFLICT (ticket_id) DO UPDATE SET agent = excluded.agent, since = excluded.since"
                    : "UPDATE ticket_scope SET agent = $a, since = strftime('%Y-%m-%dT%H:%M:%SZ', 'now') WHERE ticket_id = $id; " +
                      "IF @@ROWCOUNT = 0 INSERT INTO ticket_scope (ticket_id, agent, since) VALUES ($id, $a, strftime('%Y-%m-%dT%H:%M:%SZ', 'now'))",
                null, ("$id", t.Id), ("$a", who));
            Event(t.Id, "scope", old, who);
        });
    }

    /// <summary>
    /// Releases <paramref name="id"/>'s scope (a no-op while it has none). With <paramref name="requireAgent"/>, refuses
    /// unless that agent currently holds it (M.TIX-T625: a CLI can't drop another's scope by accident); without it, any
    /// caller can clear a stray binding.
    /// </summary>
    public void ClearScope(string id, string? requireAgent = null)
    {
        InWrite(() =>
        {
            var t = RequireTicket(id);
            var old = Scope(t.Id);
            if (old is null) return;
            if (requireAgent is { Length: > 0 } want && !string.Equals(old, want, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{t.Id} is scoped to {old}, not {want}; {want} can't clear it.");
            Exec("DELETE FROM ticket_scope WHERE ticket_id = $id", null, ("$id", t.Id));
            Event(t.Id, "scope", old, null);
        });
    }

    /// <summary>The agent <paramref name="id"/> is bound to (M.TIX-T625), or null while it's unscoped.</summary>
    public string? Scope(string id) =>
        Rows("SELECT agent FROM ticket_scope WHERE ticket_id = $id COLLATE NOCASE", r => r.GetString(0), ("$id", id)).FirstOrDefault();

    /// <summary>Every scoped ticket's agent, by ticket ID (any case).</summary>
    public IReadOnlyDictionary<string, string> Scopes() =>
        Rows("SELECT ticket_id, agent FROM ticket_scope", r => (r.GetString(0), r.GetString(1)))
            .ToDictionary(x => x.Item1, x => x.Item2, StringComparer.OrdinalIgnoreCase);
}
