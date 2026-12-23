using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Base.Data;
using Mail.Data.Mailbox;
using Npgsql;

namespace Mail.Compose;

/// <summary>The one row of a person's writing window (<c>mail_writing</c>). Every statement names the owner (DATA-01).</summary>
public sealed record Writing(Guid Key, string Origin, string Mode, Guid? AccountId, string To, string Cc, string Bcc, string Subject, string Text, string? InReplyTo, IReadOnlyList<OutgoingFile> Files,
    string DraftId, string? Problem, int LeftOut, string StartHash)
{
    /// <summary>The Message-IDs of the conversation the mail answers in; kept as words with a blank between (an id holds none).</summary>
    public IReadOnlyList<string> References { get; init; } = [];
    public string ToName { get; init; } = "";

    /// <summary>Whether anything was typed, attached or removed since the window began.</summary>
    public bool Changed => Hash() != StartHash;

    public string Hash() => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001f', [To.Trim(), Cc.Trim(), Bcc.Trim(), Subject.Trim(), Text, .. Files.Select(f => f.Name + ":" + f.Data.Length)]))));

    public ComposeInput ToInput() => new(ComposeChecks.Split(To), ComposeChecks.Split(Cc), ComposeChecks.Split(Bcc), Subject.Trim(), Text, InReplyTo, Files, AccountId) { References = References };

    /// <summary>What was typed, with the line ends of a browser made plain.</summary>
    public static string Plain(string text) => text.Replace("\r\n", "\n");

    private sealed record Meta(string Name, string Type);

    private const string Columns = "id, origin, mode, account_id, to_text, cc_text, bcc_text, subject, body, in_reply_to, meta::text, files, draft_id, problem, left_out, start_hash, refs, to_name";

    private static Writing Map(NpgsqlDataReader r)
    {
        var meta = JsonSerializer.Deserialize<List<Meta>>(r.GetString(10)) ?? [];
        var data = r.GetFieldValue<byte[][]>(11);
        return new Writing(r.GetGuid(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetGuid(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7), r.GetString(8),
            r.IsDBNull(9) ? null : r.GetString(9), [.. meta.Zip(data, (m, d) => new OutgoingFile(m.Name, m.Type, d))], r.GetString(12), r.IsDBNull(13) ? null : r.GetString(13), r.GetInt32(14), r.GetString(15)) { References = r.GetString(16).Split(' ', StringSplitOptions.RemoveEmptyEntries), ToName = r.GetString(17) };
    }

    public static async Task<Writing?> ReadAsync(NpgsqlDataSource db, Guid owner, CancellationToken ct) =>
        (await db.QueryAsync($"select {Columns} from mail_writing where owner_id = $1", Map, ct, owner)).FirstOrDefault();

    public static async Task<Writing?> LockAsync(SqlTx tx, Guid owner, CancellationToken ct) =>
        (await tx.QueryAsync($"select {Columns} from mail_writing where owner_id = $1 for update", Map, ct, owner)).FirstOrDefault();

    private const string SaveSql = """
        insert into mail_writing (owner_id, id, origin, mode, account_id, to_text, cc_text, bcc_text, subject, body, in_reply_to, meta, files, draft_id, problem, left_out, start_hash, refs, to_name)
        values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12::jsonb, $13, $14, $15, $16, $17, $18, $19)
        on conflict (owner_id) do update set id = excluded.id, origin = excluded.origin, mode = excluded.mode, account_id = excluded.account_id, to_text = excluded.to_text, cc_text = excluded.cc_text,
          bcc_text = excluded.bcc_text, subject = excluded.subject, body = excluded.body, in_reply_to = excluded.in_reply_to, meta = excluded.meta, files = excluded.files, draft_id = excluded.draft_id,
          problem = excluded.problem, left_out = excluded.left_out, start_hash = excluded.start_hash, refs = excluded.refs, to_name = excluded.to_name, updated = now()
        """;

    private object?[] Args(Guid owner) =>
    [
        owner, Key, Origin, Mode, AccountId, To, Cc, Bcc, Subject, Text, InReplyTo, JsonSerializer.Serialize(Files.Select(f => new Meta(f.Name, f.ContentType))), Files.Select(f => f.Data).ToArray(),
        DraftId, Problem, LeftOut, StartHash, string.Join(' ', References), ToName,
    ];

    public Task SaveAsync(NpgsqlDataSource db, Guid owner, CancellationToken ct) => db.ExecAsync(SaveSql, ct, Args(owner));

    public async Task SaveAsync(SqlTx tx, Guid owner, CancellationToken ct) => await tx.ExecAsync(SaveSql, ct, Args(owner));
}
