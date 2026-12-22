using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Base.Core;
using Base.Data;
using Mail.Data.Mailbox;
using Npgsql;

namespace Mail.Logic;

/// <summary>What a proposal to send or to save as a draft holds: the account it goes through is part of it (and so of the hash). The mail's files are not part of it: a model cannot hand over bytes (DECISIONS 2).</summary>
public sealed record MailPayload(IReadOnlyList<string> To, IReadOnlyList<string> Cc, IReadOnlyList<string> Bcc, string Subject, string Text, string? InReplyTo, Guid AccountId = default)
{
    public OutgoingMail ToOutgoing() => new(To, Cc, Bcc, Subject, Text, InReplyTo, []);
}

/// <summary>One mail of a proposal to move: the folder it is in and its Gmail id. <paramref name="Uid"/> is 0; a proposal made before mails were named by their id still carries the number it had.</summary>
public sealed record MoveItem(string Folder, uint Uid, string GmailId = "");

/// <summary>A mail a run of a move proposal moved: where it was, its Gmail id, so the undo can find it in the target (its UID there is new), and the labels it had, which the undo gives back.</summary>
public sealed record MovedItem(string Folder, uint Uid, string GmailId, IReadOnlyList<string>? Labels = null);

/// <summary>What a run of a move proposal remembers for its undo, written next to its payload (not part of the hash, which covers the payload's own members).</summary>
public sealed record MovedPayload(string Target, IReadOnlyList<MovedItem>? Undo, Guid AccountId = default);

/// <summary>What a proposal to move holds: the group of mails (folder and Gmail id each) and the folder they go to (DECISIONS 9).</summary>
public sealed record MovePayload(string Target, IReadOnlyList<MoveItem> Mails, Guid AccountId = default);

/// <summary>A row of <c>mail_proposal</c> as read; the payload is the text of the jsonb.</summary>
public sealed record StoredProposal(Guid Id, string Kind, string Payload, string Hash, string State);

/// <summary>
/// The AI's proposals (slice C, DECISIONS 3 and 4): stored for one person, hashed, and checked again before a dangerous tool runs one. Every statement names the owner (DATA-03).
/// The hash is SHA-256 of the canonical JSON of the payload: the record serialised in the order of its members, in one fixed form. It is written <c>sha256:</c> and 64 hex digits:
/// the tool door takes every long run of letters and digits with the entropy of random bytes for a secret and removes it from an answer, so a bare hex hash would never reach the model (the prefix is not part of that run).
/// The hash is always worked out again from the stored payload, never taken from the column alone, so a row changed behind the card's back is refused.
/// </summary>
public static class ProposalStore
{
    public const string Send = "send", Draft = "draft", Move = "move";
    public const string Open = "open", Done = "done";
    public const string HashPrefix = "sha256:";

    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The payload as canonical JSON.</summary>
    public static string Canonical<T>(T payload) => JsonSerializer.Serialize(payload, Format);

    public static string HashOf(string canonical) => HashPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));

    /// <summary>The columns of a proposal of this person, by id. <c>for update</c> is added by a run, so two runs of one proposal cannot both pass.</summary>
    private const string Select = "select id, kind, payload::text, hash, state from mail_proposal where id = $1 and owner_id = $2";

    public static StoredProposal Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4));

    /// <summary>Stores a new open proposal for the person and returns its id and hash.</summary>
    public static async ValueTask<(Guid Id, string Hash)> AddAsync<T>(SqlTx tx, Guid owner, Guid account, string kind, T payload, CancellationToken ct)
    {
        var json = Canonical(payload);
        var id = Ids.New();
        var hash = HashOf(json);
        await tx.ExecAsync("insert into mail_proposal (id, owner_id, kind, payload, hash, account_id) values ($1, $2, $3, $4::text::jsonb, $5, $6)", ct, id, owner, kind, json, hash, account);
        return (id, hash);
    }

    /// <summary>The proposal of this person with this id, locked for the run; null when there is none or it is somebody else's.</summary>
    public static async ValueTask<StoredProposal?> LockAsync(SqlTx tx, Guid owner, Guid id, CancellationToken ct) =>
        (await tx.QueryAsync(Select + " for update", Read, ct, id, owner)).FirstOrDefault();

    /// <summary>The proposal of this person with this id, for a preview; null when there is none or it is somebody else's.</summary>
    public static async ValueTask<StoredProposal?> FindAsync(SqlScope sql, Guid owner, Guid id, CancellationToken ct) =>
        (await sql.QueryAsync(Select, Read, ct, id, owner)).FirstOrDefault();

    /// <summary>
    /// Whether this stored proposal may be shown or run with the hash the caller names: it exists (for this person: the statement asked for the owner), has this kind, is open, and its payload still has the hash
    /// the card showed. A refusal says nothing about other people's proposals: not found and not yours look the same.
    /// </summary>
    public static Result<T> Verify<T>(StoredProposal? stored, string kind, string hash) where T : class
    {
        if (stored is null || stored.Kind != kind) return Error.NotFound("proposal.not_found", "No such proposal.");
        if (stored.State != Open) return Error.Conflict("proposal.not_open", "This proposal was already run or dropped.");
        T? payload;
        try { payload = JsonSerializer.Deserialize<T>(stored.Payload, Format); }
        catch (JsonException) { payload = default; }
        if (payload is null) return Error.Conflict("proposal.changed", "The proposal is not what was shown.");
        var now = HashOf(Canonical(payload));
        if (!Same(now, stored.Hash) || !Same(now, hash.Trim())) return Error.Conflict("proposal.changed", "The proposal is not what was shown. Ask again.");
        return payload;
    }

    /// <summary>Marks a proposal as run. False when it was not open any more (a second run).</summary>
    public static async ValueTask<bool> MarkDoneAsync(SqlTx tx, Guid owner, Guid id, CancellationToken ct) =>
        await tx.ExecAsync("update mail_proposal set state = 'done' where id = $1 and owner_id = $2 and state = 'open'", ct, id, owner) == 1;

    /// <summary>Marks an open proposal of this person as dropped (the AI's own change of mind). False when it was not open any more.</summary>
    public static async ValueTask<bool> DropAsync(SqlTx tx, Guid owner, Guid id, CancellationToken ct) =>
        await tx.ExecAsync("update mail_proposal set state = 'dropped' where id = $1 and owner_id = $2 and state = 'open'", ct, id, owner) == 1;

    /// <summary>
    /// Writes down, in a move proposal, the mails that were moved and can be taken back (for <c>undo_move_proposal</c>; a half done run keeps the proposal open, and its next try leaves these alone). An empty list takes it out, so a second undo
    /// finds nothing. The list stands beside the payload's own members and is not part of the hash. The caller holds the row (<see cref="LockAsync"/>).
    /// </summary>
    public static async ValueTask RememberMovedAsync(SqlTx tx, Guid owner, Guid id, IReadOnlyList<MovedItem> moved, CancellationToken ct)
    {
        if (moved.Count == 0) await tx.ExecAsync("update mail_proposal set payload = payload - 'undo' where id = $1 and owner_id = $2", ct, id, owner);
        else await tx.ExecAsync("update mail_proposal set payload = payload || jsonb_build_object('undo', $3::text::jsonb) where id = $1 and owner_id = $2", ct, id, owner, Canonical(moved));
    }

    public static MovedPayload? ReadMoved(StoredProposal stored)
    {
        try { return JsonSerializer.Deserialize<MovedPayload>(stored.Payload, Format); }
        catch (JsonException) { return null; }
    }

    private static bool Same(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
