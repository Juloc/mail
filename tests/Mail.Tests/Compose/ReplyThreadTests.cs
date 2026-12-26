using System.Text.RegularExpressions;
using Base.Data;
using Base.Ui;
using Mail.Compose;
using Mail.Data.Mailbox;
using Mail.Outbox;
using Mail.Reading;

namespace Mail.Tests.Compose;

/// <summary>A reply stays in its conversation (In-Reply-To, References), the window starts where the person writes, and its bar says whom the mail is for. Made-up mail only (SEC-06).</summary>
public sealed partial class WritingWindowTests
{
    private static async Task<(Rig Rig, string Link)> AnswerableAsync()
    {
        var rig = await Rig.StartAsync();
        rig.H.Server.Add("INBOX", "Lena Muster <lena@example.com>", "Treffen", "Passt Donnerstag?");
        rig.H.Server.Bodies[("INBOX", 1)] = rig.H.Server.Bodies[("INBOX", 1)] with { MessageId = "second@example.com", References = ["first@example.com"] };
        await rig.SyncAsync(rig.Mia.Id, rig.Mia.Account);
        return (rig, $"/compose?account={rig.Mia.Account:D}&mail={rig.H.Server.Mails[0].GmailId}&mode=reply");
    }

    [Fact]
    public async Task A_reply_names_the_mail_it_answers_and_the_conversation_and_a_draft_and_the_outbox_keep_it()
    {
        var (rig, reply) = await AnswerableAsync();
        await using var _ = rig;
        await rig.OpenAsync(reply);
        var key = await rig.KeyAsync();
        await rig.PostAsync("/compose?w=save", Rig.Fields(key, "lena@example.com", "Re: Treffen", "Ja"), save: true);
        await rig.PostAsync("/compose?w=close", Rig.Fields(key, "lena@example.com", "Re: Treffen", "Ja"));
        var draft = Assert.Single(rig.H.Server.Drafts);
        Assert.Equal("second@example.com", draft.InReplyTo);
        Assert.Equal(["first@example.com", "second@example.com"], draft.References);

        await rig.OpenAsync(reply);
        await rig.PostAsync("/compose?w=send", Rig.Fields(await rig.KeyAsync(), "lena@example.com", "Re: Treffen", "Ja, passt"));
        // taken back into the window and sent again: still the same conversation
        var id = await rig.H.Data.Write.ScalarAsync<Guid>("select id from mail_outbox where owner_id = $1", Ct, rig.Mia.Id);
        await rig.PostAsync($"/compose/{id:D}/undo", []);
        // still a reply: the person goes on in the text
        Assert.Matches("name=\"wtext\"[^>]*data-first", await rig.PageAsync("/"));
        await rig.PostAsync("/compose?w=send", Rig.Fields(await rig.KeyAsync(), "lena@example.com", "Re: Treffen", "Ja, passt"));
        Assert.Equal(1, await rig.H.SendDueAsync());
        var sent = Assert.Single(rig.H.Server.Sent);
        Assert.Equal("second@example.com", sent.InReplyTo);
        Assert.Equal(["first@example.com", "second@example.com"], sent.References);
    }

    [Fact]
    public async Task The_page_without_the_window_keeps_the_conversation_too()
    {
        var (rig, reply) = await AnswerableAsync();
        await using var _ = rig;
        var page = await rig.PageAsync(reply);
        Assert.Contains("name=\"irt\" value=\"second@example.com\"", page);
        Assert.Contains("name=\"refs\" value=\"first@example.com second@example.com\"", page);
        await rig.PostAsync(reply, [("act", "send"), ("to", "lena@example.com"), ("subject", "Re: Treffen"), ("text", "Ja"), ("irt", "second@example.com"), ("refs", "first@example.com second@example.com")]);
        Assert.Equal(1, await rig.H.SendDueAsync());
        Assert.Equal(["first@example.com", "second@example.com"], Assert.Single(rig.H.Server.Sent).References);
    }

    [Fact]
    public async Task A_reply_starts_in_the_text_a_new_mail_in_To_and_the_bar_names_the_recipient()
    {
        var (rig, reply) = await AnswerableAsync();
        await using var _ = rig;
        await rig.OpenAsync();
        var page = await rig.PageAsync("/");
        Assert.Matches("name=\"wto\"[^>]*data-first", page);
        Assert.Contains("<b>Neue Mail</b>", page);
        Assert.DoesNotContain("Mehrere mit Komma trennen", page);
        Assert.Contains("data-pick=\"pick-wfiles\"", page);
        Assert.Contains("class=\"more-toggle fold-quiet\"", page);

        await rig.OpenAsync(reply);
        page = await rig.PageAsync("/");
        Assert.Matches("name=\"wtext\"[^>]*data-first", page);
        Assert.Contains("<b>Entwurf an Lena Muster</b><span>Re: Treffen</span>", page);
        Assert.Contains("schrieb Lena Muster:", page);
    }

    [Fact]
    public void The_line_over_a_quote_is_in_the_persons_language_and_time_and_is_known_as_a_quote()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var when = new DateTimeOffset(2026, 12, 22, 13, 30, 0, TimeSpan.Zero);
        var catalog = new TextCatalog(Texts.Load(Texts.Languages, [typeof(Page).Assembly, typeof(ComposePage).Assembly]));
        var de = Drafting.QuoteLine(catalog.For("de"), zone, when, "Lena Muster <lena@example.com>");
        var en = Drafting.QuoteLine(catalog.For("en"), zone, when, "Lena Muster <lena@example.com>");
        Assert.Equal("Am 22.12.2026 um 14:30 schrieb Lena Muster:", de);
        Assert.Equal("On 22 Dec 2026 at 14:30 Lena Muster wrote:", en);
        foreach (var line in new[] { de, en })
            Assert.True(QuoteSplit.Split("Ja.\n\n" + line + "\n> Passt?")[1] is { Quote: true } run && run.Text.StartsWith(line, StringComparison.Ordinal), line);
    }

    [Fact]
    public void Only_plain_ids_are_taken_and_a_long_conversation_keeps_its_first_and_last_twenty()
    {
        Assert.Null(ThreadIds.Clean("a@example.com\r\nBcc: x@example.com"));
        Assert.Null(ThreadIds.Clean("two ids"));
        Assert.Equal("a@example.com", ThreadIds.Clean(" <a@example.com> "));
        var many = Enumerable.Range(1, 40).Select(i => $"m{i}@example.com").ToList();
        var cut = ThreadIds.Cut(many);
        Assert.Equal(ThreadIds.Most, cut.Count);
        Assert.Equal(["m1@example.com", "m21@example.com"], cut.Take(2));
        Assert.Equal("m40@example.com", cut[^1]);
        var bad = new ComposeInput(["a@example.com"], [], [], "s", "t", null, []) { References = ["x\ny"] };
        Assert.False(ComposeChecks.Check(bad, requireTo: true).Ok);
    }

    [Fact]
    public void An_outbox_row_from_before_the_references_still_reads()
    {
        var old = OutboxPayload.Read("""{"To":["a@example.com"],"Cc":[],"Bcc":[],"Subject":"s","Text":"t","InReplyTo":null,"Files":[],"MessageId":null}""");
        Assert.NotNull(old);
        Assert.Null(old.References);
    }

    [Theory]
    [InlineData("Lena Muster")]
    [InlineData("Muster, Lena")]
    [InlineData("Lena \"die Muster\"")]
    [InlineData("x\" <evil@example.net>, \"y")]
    [InlineData("evil@example.net, Lena")]
    [InlineData("<evil@example.net>")]
    [InlineData("a; evil@example.net")]
    [InlineData("=?utf-8?q?=3Cevil=40example.net=3E=2C?=")]
    [InlineData("back\\slash\\")]
    [InlineData("group: evil@example.net;")]
    public void A_strangers_name_stays_one_recipient_with_its_own_address(string name)
    {
        var written = ComposeChecks.Recipient(name, "lena@example.com");
        var read = ComposeChecks.Split(written + ", ben@example.com");
        Assert.Equal(2, read.Count);
        Assert.Equal(["lena@example.com", "ben@example.com"], read.Select(ComposeChecks.AddressOf));
        Assert.All(read, r => Assert.True(ComposeChecks.IsRecipient(r), r));
        var message = new ComposeInput([.. read], [], [], "s", "t", null, []);
        Assert.True(ComposeChecks.Check(message, requireTo: true).Ok, written);
    }

    [Fact]
    public async Task Taking_back_a_forward_opens_it_as_one_again_where_the_person_wrote_and_an_empty_To_has_its_own_words()
    {
        var (rig, reply) = await AnswerableAsync();
        await using var _ = rig;
        await rig.OpenAsync(reply.Replace("mode=reply", "mode=forward"));
        await rig.PostAsync("/compose?w=send", Rig.Fields(await rig.KeyAsync(), "", "Fwd: Treffen", "Schau mal"));
        Assert.Contains("Trag einen Empfänger ein.", await rig.PageAsync("/"));
        await rig.PostAsync("/compose?w=send", Rig.Fields(await rig.KeyAsync(), "lena@example.com", "Fwd: Treffen", "Schau mal"));
        var id = await rig.H.Data.Write.ScalarAsync<Guid>("select id from mail_outbox where owner_id = $1", Ct, rig.Mia.Id);

        var back = await rig.PostAsync($"/compose/{id:D}/undo?next=%2Fsent", []);

        Assert.Equal("/sent", back.Headers.Location!.OriginalString);
        Assert.Contains("Weiterleiten", await rig.PageAsync("/"));
    }

    [Fact]
    public async Task The_window_is_the_bar_wherever_it_was_not_brought_up()
    {
        var (rig, reply) = await AnswerableAsync();
        await using var _ = rig;
        await rig.OpenAsync(reply);

        Assert.Contains("<b-window class=\"cw\" data-state=\"open\"", await rig.PageAsync("/"));
        // another device: the same session cookie, nothing about the window
        rig.Cookie = rig.H.Kit.Get("/", rig.Mia.Session).Headers.GetValues("Cookie").Single();
        Assert.Contains("<b-window class=\"cw\" data-state=\"small\"", await rig.PageAsync("/"));
    }

    [Fact]
    public void Bare_addresses_split_as_before_and_a_line_that_cannot_be_read_is_refused()
    {
        Assert.Equal(["a@example.com", "b@example.com", "c@example.com"], ComposeChecks.Split("a@example.com; b@example.com c@example.com"));
        Assert.False(ComposeChecks.Check(new ComposeInput([.. ComposeChecks.Split("Lena <lena>")], [], [], "s", "t", null, []), requireTo: true).Ok);
        Assert.False(ComposeChecks.IsRecipient("A <a@example.com>, B <b@example.com>"));
    }

    [Fact]
    public async Task A_reply_writes_the_name_and_keeps_it_through_send_and_undo_and_the_page_shows_it_too()
    {
        var (rig, reply) = await AnswerableAsync();
        await using var _ = rig;
        Assert.Contains("value=\"Lena Muster <lena@example.com>\"", await rig.PageAsync(reply));
        await rig.OpenAsync(reply);
        var page = await rig.PageAsync("/");
        Assert.Contains("value=\"Lena Muster <lena@example.com>\"", page);
        await rig.PostAsync("/compose?w=send", Rig.Fields(await rig.KeyAsync(), "Lena Muster <lena@example.com>", "Re: Treffen", "Ja"));
        var id = await rig.H.Data.Write.ScalarAsync<Guid>("select id from mail_outbox where owner_id = $1", Ct, rig.Mia.Id);
        await rig.PostAsync($"/compose/{id:D}/undo", []);
        Assert.Contains("<b>Entwurf an Lena Muster</b>", await rig.PageAsync("/"));
        await rig.PostAsync("/compose?w=send", Rig.Fields(await rig.KeyAsync(), "Lena Muster <lena@example.com>", "Re: Treffen", "Ja"));
        Assert.Equal(1, await rig.H.SendDueAsync());
        Assert.Equal(["Lena Muster <lena@example.com>"], Assert.Single(rig.H.Server.Sent).To);
    }

    [Fact]
    public async Task A_draft_opened_again_takes_every_recipient_apart_from_their_name_the_blind_ones_too()
    {
        await using var rig = await Rig.StartAsync();
        var draft = rig.H.Server.Add("[Gmail]/Drafts", "me@example.com", "Halb", "Text");
        string[] people = ["Muster, Lena <lena@example.com>", "x@evil.example.net, Friend <friend@example.com>"];
        rig.H.Server.Bodies[("[Gmail]/Drafts", draft.Uid)] = rig.H.Server.Bodies[("[Gmail]/Drafts", draft.Uid)] with { To = people, Cc = people };
        rig.H.Server.Bccs[draft.GmailId] = [.. people];
        await rig.SyncAsync(rig.Mia.Id, rig.Mia.Account);

        await rig.OpenAsync($"/compose?account={rig.Mia.Account:D}&draft={draft.GmailId}");
        const string written = "\"Muster, Lena\" <lena@example.com>, friend@example.com";
        var page = await rig.PageAsync("/");
        foreach (var field in new[] { "wto", "wcc", "wbcc" }) Assert.Matches($"name=\"{field}\"[^>]* value=\"{Regex.Escape(written)}\"", page);
        await rig.PostAsync("/compose?w=send", [("wkey", await rig.KeyAsync()), ("wnext", "/"), ("wto", written), ("wcc", written), ("wbcc", written), ("wsubject", "Halb"), ("wtext", "Text")]);
        Assert.Equal(1, await rig.H.SendDueAsync());
        var sent = Assert.Single(rig.H.Server.Sent);
        Assert.Equal(["\"Muster, Lena\" <lena@example.com>", "friend@example.com"], sent.Bcc);
    }
}
