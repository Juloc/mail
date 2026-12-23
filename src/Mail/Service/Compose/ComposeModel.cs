using System.Globalization;
using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Reading;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Mail.Compose;

/// <summary>
/// What the compose page starts with (from the account of the mail answered, else the first by name; the accounts to choose from come along): nothing, or the answer to a mail, or its forward, filled from the mail read with <c>markSeen: false</c> (opening a compose page does not mark the mail as read). Reply: the sender, "Re: " and the quoted text;
/// reply to all adds the other recipients as Cc and leaves the person's own address out; a Reply-To that is not the sender takes the sender's place, and the draft says so. A mail the person wrote (it lies in the sent folder) is answered to whom it went; forward: "Fwd: " and the quoted text. The attachments of a forwarded mail are not taken along; the draft counts them so the page can say so.
/// </summary>
[NoTool("the AI writes through proposals")]
public sealed class ComposeModel(IServiceProvider services) : Service<ComposeRequest, ComposeDraft>
{
    private const int MaxQuote = 20_000;

    public override ServiceInfo Info => new(Op.Execute, "mail.read");

    protected override Error? Validate(ComposeRequest input)
    {
        var v = new Validator();
        v.OneOf("mode", input.Mode, [ComposeRequest.New, ComposeRequest.Reply, ComposeRequest.ReplyAll, ComposeRequest.Forward]);
        if (input.Mode != ComposeRequest.New && string.IsNullOrEmpty(input.FolderId) && string.IsNullOrEmpty(input.MailId)) v.Fail("folder", Validator.Required);
        return v.Error;
    }

    protected override async ValueTask<Result<ComposeDraft>> Run(Call<ComposeRequest> c)
    {
        var store = services.GetService<AccountStore>();
        var from = await ComposeAccounts.PickAsync(store, c.UserId, c.In.AccountId, c.Ct);
        if (!from.Ok) return from.Error!;
        var choices = (await store!.ListAsync(c.UserId, c.Ct)).Select(a => new FromChoice(a.Id, a.Label)).ToList();
        if (c.In.Mode == ComposeRequest.New) return new ComposeDraft([], [], "", "", null, choices, from.Value.Id);
        if (services.GetService<IMailServerFactory>() is null) return ComposeAccounts.NotConnected;
        await using var server = await Mail.Tools.MailAccess.OpenAsync(services, c.UserId, from.Value.Id, c.Ct);
        if (server is null) return ComposeAccounts.NotConnected;
        MailBody body;
        var own = false;          // the person wrote it: it lies in the sent folder
        int files;                // what a forward would leave behind: the files the reading page shows
        if (c.In.MailId is { Length: > 0 } mailId)
        {
            // by the lasting id, as the reading page names a mail: never by a remembered number (DECISIONS 36)
            if (!ConversationQuery.IsId(mailId) || services.GetService<NpgsqlDataSource>() is not { } db || await CachedMail.OfAsync(db, c.UserId, from.Value.Id, mailId, c.Ct) is not { } cached) return NotFound;
            IReadOnlyList<ThreadMail> read;
            try { read = await server.ReadThreadAsync([CachedMail.RefOf(cached.Copies, mailId)], c.Ct); }
            catch (MailServerException e) { return ReadConversation.Failed(e); }
            if (read.Count == 0) return NotFound;
            own = read[0].Sent || CachedMail.SentOf(cached.Copies).Contains(mailId);
            files = MailShape.NeedsFrame(read[0].Text, read[0].Html) ? read[0].Files.Count(f => !f.Inline) : read[0].Files.Count;
            body = new MailBody(read[0].Header, read[0].To, read[0].Cc, MailShape.TextOf(read[0]).Text, null, [], read[0].ReplyTo);
        }
        else
        {
            try { body = await server.BodyAsync(c.In.FolderId!, c.In.Uid, markSeen: false, c.Ct); }
            catch (Exception e) when (e is not OperationCanceledException) { return NotFound; }

            // the page names the mail by its number: when Mail's copy knows another mail under it than the server does (a folder with new numbers), no answer is written to the wrong person (DECISIONS 36)
            var known = await store.CachedGmailIdAsync(c.UserId, from.Value.Id, c.In.FolderId!, c.In.Uid, c.Ct);
            if (known is { Length: > 0 } && known != body.Header.GmailId) return NotFound;
            files = body.Attachments.Count;
        }

        var quote = Quote(body);
        var subject = body.Header.Subject;
        if (c.In.Mode == ComposeRequest.Forward) return new ComposeDraft([], [], Prefix("Fwd: ", subject), "\n\n" + quote, null, choices, from.Value.Id, LeftOut: files);

        // the mail's own message id is not part of the contract (IMailServer), so the reply is not threaded by header yet
        var all = c.In.Mode == ComposeRequest.ReplyAll;
        var mine = from.Value.Address;
        var (to, cc, instead) = Recipients(body, own, all, mine);
        return new ComposeDraft(to, cc, Prefix("Re: ", subject), "\n\n" + quote, null, choices, from.Value.Id, instead);
    }

    /// <summary>Whom a reply goes to, and the sender it does not go to when the mail's Reply-To names someone else.</summary>
    private static (List<string> To, List<string> Cc, string? InsteadOf) Recipients(MailBody body, bool own, bool all, string mine)
    {
        bool Mine(string a) => string.Equals(a, mine, StringComparison.OrdinalIgnoreCase);

        // only what is one address: a crafted line must not fall apart into several in the form
        static List<string> Addresses(IEnumerable<string> lines) =>
            [.. lines.Select(ComposeChecks.AddressOf).Where(ComposeChecks.IsAddress).Distinct(StringComparer.OrdinalIgnoreCase).Take(ComposeChecks.MaxRecipients)];

        // answering a mail the person wrote (the newest of a conversation is often their own) goes to whom it went, not to themselves
        if (own)
        {
            var went = Addresses(body.To).Where(a => !Mine(a)).ToList();
            var copy = all ? Addresses(body.Cc).Where(a => !Mine(a) && !went.Contains(a, StringComparer.OrdinalIgnoreCase)).ToList() : [];
            if (went.Count > 0) return (went, copy, null);
            if (copy.Count > 0) return (copy, [], null);
        }

        var sender = ComposeChecks.AddressOf(body.Header.From);
        var asked = Addresses(body.ReplyTo ?? []);
        var elsewhere = !own && asked.Count > 0 && !(asked.Count == 1 && string.Equals(asked[0], sender, StringComparison.OrdinalIgnoreCase));
        var to = elsewhere ? asked : Addresses([body.Header.From]);
        var instead = elsewhere ? sender : null;
        if (!all) return (to, [], instead);

        var others = Addresses(body.To.Concat(body.Cc)).Where(a => !Mine(a) && !to.Contains(a, StringComparer.OrdinalIgnoreCase) && !string.Equals(a, sender, StringComparison.OrdinalIgnoreCase)).ToList();
        var first = to.Where(a => !Mine(a)).ToList();
        if (first.Count > 0) return (first, others, instead);
        return others.Count > 0 ? (others, [], instead) : (to, [], instead);          // a note to oneself alone still has somewhere to go
    }

    private static Error NotFound => Error.NotFound("mail.not_found", "The mail was not found.");

    private static string Prefix(string prefix, string subject) => subject.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? subject : prefix + subject;

    private static string Quote(MailBody body)
    {
        var text = body.Text ?? "";
        if (text.Length > MaxQuote) text = text[..MaxQuote];
        var lines = text.Replace("\r\n", "\n").Split('\n').Select(l => l.Length == 0 ? ">" : "> " + l);
        return $"Am {body.Header.Date.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} schrieb {body.Header.From}:\n" + string.Join('\n', lines);
    }
}
