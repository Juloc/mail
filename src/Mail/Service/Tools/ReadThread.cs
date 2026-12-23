using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;

namespace Mail.Tools;

/// <param name="Thread">The thread id of a mail, as list_mail, search_mail and read_mail give it.</param>
/// <param name="Account">The account's address or id, as those tools give it. Needed when the person has several accounts.</param>
public sealed record ReadThreadInput(string Thread, string? Account = null);

/// <summary>One mail of a conversation: who wrote it when, and its text as plain text (cut when the whole conversation would be longer than <see cref="ReadThread.MaxText"/>, newest mails first).</summary>
public sealed record ThreadText(string Folder, uint Uid, string Id, string From, DateTimeOffset Date, string Subject, IReadOnlyList<string> To, string Text, bool TextCut);

/// <param name="Mails">The conversation, oldest first, at most <see cref="ReadThread.MaxMails"/> (the newest ones when there are more).</param>
/// <param name="Older">How many older mails of the conversation are left out because of the limit.</param>
/// <param name="Gone">How many mails of the conversation Mail's copy knows but the mailbox does not have any more.</param>
public sealed record ThreadContent(string Account, string Thread, IReadOnlyList<ThreadText> Mails, int Older, int Gone);

/// <summary>
/// Reads a whole conversation as plain text, oldest first (DECISIONS 35). Which mails belong to it comes from Mail's own copy (the thread id of the header cache, one entry per Gmail message even when it sits in several folders); the texts are read from
/// the mailbox with <c>markSeen: false</c> (EXAMINE and BODY.PEEK), so nothing becomes read (DECISIONS 8). At most <see cref="MaxMails"/> mails, and together at most <see cref="MaxText"/> characters of text, filled from the newest mail back: the newest
/// words matter most and a long thread repeats its own history. Like every live read it answers <c>mail.slow</c> when Gmail does not answer within the limit.
/// </summary>
[Tool(Main = true)]
public sealed class ReadThread(IServiceProvider services) : Service<ReadThreadInput, ThreadContent>
{
    public const int MaxMails = 20, MaxText = 8000;

    public override ServiceInfo Info => new(Op.Read, "mail.read") { Transient = true, ForeignText = true };

    protected override Error? Validate(ReadThreadInput input)
    {
        var v = new Validator();
        v.Text("thread", input.Thread, 200);
        v.OptionalText("account", input.Account, 200);
        return v.Error;
    }

    // Mail's copy of the headers (never a text): $1 owner, $2 account, $3 thread. The newest first, so the limit keeps the newest ones.
    private const string ThreadSql = """
        select folder_id, uid, gmail_id from mail_header
        where owner_id = $1 and account_id = $2 and thread_id = $3
        order by coalesce(arrived, date) desc, uid desc, folder_id limit 400
        """;

    protected override async ValueTask<Result<ThreadContent>> Run(Call<ReadThreadInput> c)
    {
        var account = await MailAccess.OneAsync(services, c.UserId, c.In.Account, c.Ct);
        if (!account.Ok) return account.Error!;
        var thread = c.In.Thread.Trim();
        var rows = await c.Sql.QueryAsync(ThreadSql, static r => (Folder: r.GetString(0), Uid: (uint)r.GetInt64(1), GmailId: r.GetString(2)), c.Ct, c.UserId, account.Value.Id, thread);
        // one entry per message: the same Gmail message sits in its labels and in All Mail under several UIDs
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var distinct = rows.Where(x => x.GmailId.Length == 0 || seen.Add(x.GmailId)).ToList();
        if (distinct.Count == 0) return Error.NotFound("mail.thread_not_found", "No such conversation.");
        var chosen = distinct.Take(MaxMails).ToList();
        return await MailAccess.LiveAsync(ct => Read(c, account.Value, thread, chosen, distinct.Count - chosen.Count, ct), c.Ct);
    }

    private async ValueTask<Result<ThreadContent>> Read(Call<ReadThreadInput> c, MailAccount account, string thread, List<(string Folder, uint Uid, string GmailId)> chosen, int older, CancellationToken ct)
    {
        var server = await MailAccess.OpenAsync(services, c.UserId, account.Id, ct);
        if (server is null) return MailAccess.NotConnected;
        var mails = new List<ThreadText>();
        var left = MaxText;
        var gone = 0;
        await using (server)
            foreach (var (folder, uid, _) in chosen)         // newest first, so the budget goes to the newest mails
            {
                MailBody body;
                try { body = await server.BodyAsync(folder, uid, markSeen: false, ct); }
                catch (MailServerException e) when (e.Code == "mail.message_missing") { gone++; continue; }
                var (text, _) = MailAccess.PlainText(body);
                var take = Math.Min(text.Length, left);
                left -= take;
                mails.Add(new ThreadText(folder, uid, body.Header.GmailId, body.Header.From, body.Header.Date, body.Header.Subject, body.To, text[..take], take < text.Length));
            }
        return new ThreadContent(account.Address, thread, [.. mails.AsEnumerable().Reverse()], older, gone);          // oldest first, by arrival as they were chosen
    }
}
