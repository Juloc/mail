using System.Net;
using Base.Core;
using Base.Data;
using Mail.Compose;
using Mail.Data.Mailbox;
using Mail.Outbox;
using static Mail.Tests.Outbox.OutboxKit;

namespace Mail.Tests.Outbox;

/// <summary>What the person sees of a mail that did not leave (DECISIONS 38): the page, sending it again, the draft, discarding, the hint on the lists and the question before a mailbox goes. Only ever the own rows.</summary>
public sealed class OutboxPageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly OutgoingFile Note = new("notiz.txt", "text/plain", [1, 2, 3]);

    private static ComposeInput Full => new(["bert@example.com"], ["carl@example.com"], ["dora@example.com"], "Einladung", "Kommt alle am Samstag.", null, [Note, new OutgoingFile("plan.pdf", "application/pdf", [4])]);

    private static async Task<Guid> FailedAsync(OutboxKit k, string reason = SendReason.Address)
    {
        var id = await k.QueueAsync(Full);
        k.Server.BeforeTaking = (_, _) => throw new MailSendException(SendFault.Final, reason);
        await k.RoundAsync();
        k.Server.BeforeTaking = null;
        return id;
    }

    private static List<KeyValuePair<string, string>> Form(string act, string subject = "Einladung", bool keepSecond = true)
    {
        List<KeyValuePair<string, string>> f = [new("act", act), new("to", "bert@example.com"), new("cc", "carl@example.com"), new("bcc", "dora@example.com"), new("subject", subject), new("text", "Kommt alle am Samstag."), new("files.keep", "0")];
        if (keepSecond) f.Add(new("files.keep", "1"));
        return f;
    }

    private static async Task<IReadOnlyList<(Guid Id, string State, string MessageId, string Subject, int Files)>> AllAsync(OutboxKit k) => await k.Data.Write.QueryAsync(
        "select id, state, message_id, payload->>'Subject', cardinality(files) from mail_outbox order by id", static r => (r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4)), Ct);

    [Fact]
    public async Task Reopening_shows_the_reason_and_keeps_the_text_and_the_files()
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await FailedAsync(k);
        var (status, html) = await k.GetAsync("/compose?outbox=" + id);
        Assert.Equal(HttpStatusCode.OK, status);
        foreach (var part in new[] { "Der Mailserver hat eine Empfängeradresse abgelehnt.", "bert@example.com", "carl@example.com", "dora@example.com", "Einladung", "Kommt alle am Samstag.", "notiz.txt", "plan.pdf", "name=\"files.keep\" value=\"1\"", $"/compose/{id}/discard" })
            Assert.Contains(part, html);
        Assert.DoesNotContain("Nächster Versuch", html);
    }

    [Fact]
    public async Task A_mail_that_still_waits_says_when_it_is_tried_next()
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await k.QueueAsync();
        k.Server.BeforeTaking = (_, _) => throw new MailSendException(SendFault.Passing, SendReason.Unreachable);
        await k.RoundAsync();
        var (_, html) = await k.GetAsync("/compose?outbox=" + id);
        Assert.Contains("Das Postfach war nicht erreichbar.", html);
        Assert.Contains("Nächster Versuch", html);
    }

    [Fact]
    public async Task Sending_again_replaces_the_row_with_the_kept_files_and_a_new_message_id()
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await FailedAsync(k);
        var before = Assert.Single(await AllAsync(k));
        var response = await k.PostAsync("/compose?outbox=" + id, Form("send", "Einladung neu", keepSecond: false));
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        var after = Assert.Single(await AllAsync(k));
        Assert.NotEqual(before.Id, after.Id);
        Assert.NotEqual(before.MessageId, after.MessageId);
        Assert.Equal(("waiting", "Einladung neu", 1), (after.State, after.Subject, after.Files));
        k.Clock.Now = DateTimeOffset.UtcNow.AddMinutes(1);
        k.Restart();
        Assert.Equal(1, await k.RoundAsync());
        var sent = Assert.Single(k.Server.Sent);
        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.Single(sent.Files).Data);
        Assert.Equal(after.MessageId, sent.MessageId);
    }

    [Fact]
    public async Task A_draft_that_fails_keeps_the_row_and_one_that_is_saved_removes_it()
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await FailedAsync(k);
        k.Factory.Closed[k.Account] = new MailServerException("mail.unreachable", "no");
        var failed = await k.PostAsync("/compose?outbox=" + id, Form("draft", "Behalte mich"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        Assert.Contains("Behalte mich", await failed.Content.ReadAsStringAsync(Ct));
        var row = Assert.Single(await AllAsync(k));
        Assert.Equal(("failed", "Einladung", 2), (row.State, row.Subject, row.Files));          // the row is as it was
        k.Factory.Closed.Clear();
        var saved = await k.PostAsync("/compose?outbox=" + id, Form("draft"));
        Assert.Equal(HttpStatusCode.SeeOther, saved.StatusCode);
        Assert.Equal(2, Assert.Single(k.Server.Drafts).Files.Count);
        Assert.Empty(await AllAsync(k));
        Assert.Empty(k.Server.Sent);
    }

    [Fact]
    public async Task Another_persons_row_is_not_found_for_the_page_the_send_the_draft_and_the_discard()
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await FailedAsync(k);
        var (other, session) = await k.Kit.AddPersonAsync("bert", "member");
        await k.Kit.AddAccountAsync(other, "bert@example.com");
        Assert.Equal(HttpStatusCode.NotFound, (await k.GetAsync("/compose?outbox=" + id, session)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await k.GetAsync($"/compose/{id}/discard", session)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await k.PostAsync("/compose?outbox=" + id, Form("send"), session)).StatusCode);
        var edit = new OutboxEdit(id, Full with { Files = [] }, [0]);
        Assert.Equal("mail.outbox_gone", (await k.RunAsync(new RequeueSend(k.Clock, k.Kit.App.Services), edit, session)).Error!.Code);
        Assert.Equal("mail.outbox_gone", (await k.RunAsync(new SaveOutboxDraft(k.Svc<Npgsql.NpgsqlDataSource>(), k.Clock, k.Kit.App.Services), edit, session)).Error!.Code);
        Assert.Equal("mail.outbox_gone", (await k.RunAsync(new DiscardOutbox(), id, session)).Error!.Code);
        Assert.Single(await AllAsync(k));
        Assert.Empty(k.Server.Drafts);
    }

    [Fact]
    public async Task A_row_that_is_being_sent_cannot_be_changed()
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await FailedAsync(k);
        await k.Data.Write.ExecAsync("update mail_outbox set state = 'sending', started = now()", Ct);
        var (_, html) = await k.GetAsync("/compose?outbox=" + id);
        Assert.Contains("Die Mail wird gerade gesendet", html);
        Assert.DoesNotContain("value=\"send\"", html);
        var edit = new OutboxEdit(id, Full with { Files = [] }, [0]);
        Assert.Equal("mail.sending", (await k.RunAsync(new RequeueSend(k.Clock, k.Kit.App.Services), edit)).Error!.Code);
        Assert.Equal("mail.sending", (await k.RunAsync(new SaveOutboxDraft(k.Svc<Npgsql.NpgsqlDataSource>(), k.Clock, k.Kit.App.Services), edit)).Error!.Code);
        Assert.Equal("mail.sending", (await k.RunAsync(new DiscardOutbox(), id)).Error!.Code);
        Assert.Single(await AllAsync(k));
    }

    [Fact]
    public async Task Discarding_asks_first_and_then_the_row_goes()
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await FailedAsync(k);
        var (status, html) = await k.GetAsync($"/compose/{id}/discard");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("Mail verwerfen?", html);
        Assert.Single(await AllAsync(k));
        Assert.Equal(HttpStatusCode.SeeOther, (await k.PostAsync($"/compose/{id}/discard", [])).StatusCode);
        Assert.Empty(await AllAsync(k));
    }

    [Fact]
    public async Task The_lists_name_the_persons_own_failed_and_waiting_mails_and_nothing_when_there_are_none()
    {
        await using var k = await OutboxKit.StartAsync();
        var (_, other) = await k.Kit.AddPersonAsync("bert", "member");
        Assert.DoesNotContain("Nicht gesendet", (await k.GetAsync("/")).Html);
        await k.QueueAsync();          // queued, not yet tried: nothing to say
        Assert.DoesNotContain("Wird noch gesendet", (await k.GetAsync("/")).Html);
        k.Server.BeforeTaking = (_, _) => throw new MailSendException(SendFault.Passing, SendReason.Busy);
        await k.RoundAsync();
        await k.QueueAsync();
        k.Server.BeforeTaking = (_, _) => throw new MailSendException(SendFault.Final, SendReason.Address);
        await k.RoundAsync();
        foreach (var url in new[] { "/", "/sent" })
        {
            var (_, html) = await k.GetAsync(url);
            Assert.Contains("Nicht gesendet (1)", html);
            Assert.Contains("Wird noch gesendet (1)", html);
        }
        var (_, theirs) = await k.GetAsync("/", other);
        Assert.DoesNotContain("Nicht gesendet", theirs);
        Assert.DoesNotContain("Wird noch gesendet", theirs);
    }

    [Fact]
    public async Task The_question_before_a_mailbox_goes_names_its_unsent_mails()
    {
        await using var k = await OutboxKit.StartAsync();
        await FailedAsync(k);
        var (_, one) = await k.GetAsync($"/settings/mailboxes/{k.Account}/remove");
        Assert.Contains("Eine noch nicht gesendete Mail dieses Postfachs geht dabei verloren.", one);
        await k.QueueAsync();
        var (_, two) = await k.GetAsync($"/settings/mailboxes/{k.Account}/remove");
        Assert.Contains("2 noch nicht gesendete Mails dieses Postfachs gehen dabei verloren.", two);
    }
}
