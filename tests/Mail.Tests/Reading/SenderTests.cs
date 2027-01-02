using Base.Data;
using Mail.Data.Mailbox;
using Mail.Reading;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Reading;

/// <summary>The scam check and the sender of an opened mail (DECISIONS 75). Made-up addresses only.</summary>
public sealed class SenderTests
{
    private const string Good = "mx.google.com; dkim=pass header.i=@example.com header.s=a; dmarc=pass (p=REJECT) header.from=example.com";
    private const string Forged = "mx.google.com; dmarc=fail header.from=example.com";
    private const string Shop = "Shop <news@example.com>";
    private const string Warning = "Diese Mail wirkt verdächtig. Schau dir den Absender an, bevor du etwas anklickst.";

    private static string Entry(string page) => page[page.IndexOf("split-entry", StringComparison.Ordinal)..];

    // one plain-text mail, as the mailbox gives it, opened
    private static async Task<string> OpenAsync(string folder, string from, string? authentication)
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Check");
        a.Server.Folders.Add(new MailFolder("[Gmail]/Spam", "Spam", "junk", 0));
        var mail = a.Server.InThread("th", folder, from, "A parcel", "please pay the fee", seen: true);
        a.Server.Body(mail, "please pay the fee", null);
        if (authentication is not null) a.Server.Authentication[mail.GmailId] = authentication;
        await kit.SyncAsync(a);
        return Entry(await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId)));
    }

    [Fact]
    public async Task A_plain_mail_of_an_unconfirmed_sender_warns() => Assert.Contains(Warning, await OpenAsync("INBOX", Shop, null));

    [Fact]
    public async Task A_plain_mail_of_a_confirmed_sender_does_not_warn()
    {
        var page = await OpenAsync("INBOX", Shop, Good);
        Assert.DoesNotContain(Warning, page);
        Assert.Contains("Echt: Die Mail kommt wirklich von example.com.", page);
    }

    [Fact]
    public async Task A_plain_mail_in_spam_warns() => Assert.Contains(Warning, await OpenAsync("[Gmail]/Spam", Shop, Good));

    [Fact]
    public async Task A_mail_the_person_sent_never_warns_and_carries_no_proof()
    {
        var page = await OpenAsync("[Gmail]/Sent Mail", "me@example.com", null);
        Assert.DoesNotContain(Warning, page);
        Assert.DoesNotContain("Nicht bestätigt", page);
    }

    [Theory]
    [InlineData(null, "Nicht bestätigt: Ob die Mail wirklich von example.com kommt, ist unklar.")]
    [InlineData(Forged, "Gefälscht: example.com sagt, dass diese Mail nicht von dort kommt.")]
    public async Task The_block_says_how_the_sender_is_proven(string? authentication, string sentence) => Assert.Contains(sentence, await OpenAsync("INBOX", Shop, authentication));

    [Fact]
    public async Task At_another_server_the_block_says_that_nobody_can_check_it()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Other Server");
        await kit.Kit.App.Services.GetRequiredService<Npgsql.NpgsqlDataSource>().ExecAsync("update mail_account set kind = $2 where id = $1", default, a.Account, AccountKind.Other);
        var mail = a.Server.InThread("th", "INBOX", Shop, "Hello", "text", seen: true);
        await kit.SyncAsync(a);

        var page = Entry(await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId)));
        Assert.Contains("Bei diesem Postfach lässt sich das nicht prüfen.", page);
        Assert.DoesNotContain(Warning, page);
    }

    [Fact]
    public async Task A_mail_of_which_only_the_head_is_known_has_no_warning_and_no_proof()
    {
        await using var kit = await ReadingKit.StartAsync(new ReadLimits(TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)));
        var a = await kit.PersonAsync("Anna Head");
        var mail = a.Server.InThread("th", "INBOX", Shop, "Slow", "only the first words", seen: true);
        await kit.SyncAsync(a);
        a.Server.Delay = TimeSpan.FromSeconds(3);

        var page = Entry(await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId)));
        Assert.Contains("news@example.com", page);
        Assert.DoesNotContain(Warning, page);
        Assert.DoesNotContain("Nicht bestätigt", page);
    }

    [Fact]
    public async Task The_block_names_every_recipient_with_the_address_and_the_head_leads_to_it()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Many");
        var mail = a.Server.InThread("th", "INBOX", Shop, "Party", "come", seen: true);
        string[] to = [.. Enumerable.Range(1, 25).Select(i => $"Guest {i} <guest{i}@example.com>")];
        a.Server.Body(mail, "come", null, to: to, cc: ["Cleo <cleo@example.com>"]);
        await kit.SyncAsync(a);

        var page = Entry(await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId)));
        for (var i = 1; i <= 25; i++) Assert.Contains($"guest{i}@example.com", page);
        Assert.Contains("cleo@example.com", page);
        Assert.Contains("<a href=\"#people-0\">Shop</a>", page);
        Assert.Contains("<a href=\"#people-0\">an ", page);
        Assert.True(page.IndexOf("id=\"people-0\"", StringComparison.Ordinal) > page.IndexOf("<details class=\"fr whole\">", StringComparison.Ordinal), "the anchor stands inside the closed row");
        Assert.Contains("href=\"/?q=news%40example.com\"", page);
    }

    [Fact]
    public async Task Turning_characters_never_reach_the_page()
    {
        const string Turn = "\u202E";
        var page = await OpenAsync("INBOX", $"Shop{Turn} <news{Turn}@exa{Turn}mple.com>", null);
        Assert.DoesNotContain(Turn, page);
        Assert.Contains("news@example.com", page);
    }

    [Fact]
    public async Task A_domain_with_foreign_letters_is_named_in_its_real_form()
    {
        // the first letter is the Cyrillic one that looks like "a"
        var page = await OpenAsync("INBOX", "Shop <news@\u0430pple.example.com>", "mx.google.com; dmarc=pass header.from=xn--pple-43d.example.com");
        Assert.Contains(Warning, page);          // confirmed, and still a look-alike
        Assert.Contains("Echt: Die Mail kommt wirklich von xn--pple-43d.example.com.", page);
        Assert.Contains("Achtung: Diese Adresse benutzt fremde Buchstaben, die wie normale aussehen können.", page);
        Assert.Contains("xn--pple-43d.example.com", page);
    }

    [Theory]
    [InlineData("example.com", null)]
    [InlineData("Mail-1.Example.COM", null)]
    [InlineData("xn--pple-43d.example.com", null)]
    [InlineData("\u0430pple.example.com", "xn--pple-43d.example.com")]
    [InlineData("b\u00FCcher.example.com", null)]
    [InlineData("caf\u00E9.example.com", null)]
    [InlineData("payp\u0251l.example.com", "xn--paypl-3jc.example.com")]
    public void Foreign_letters_have_their_real_form(string domain, string? real) => Assert.Equal(real, SenderAddress.RealForm(domain));

    [Theory]
    [InlineData(Good, false, true, SenderProof.Confirmed)]
    [InlineData(null, false, true, SenderProof.Unconfirmed)]
    [InlineData(Forged, false, true, SenderProof.Forged)]
    [InlineData(Good, false, false, SenderProof.Unknown)]
    [InlineData(Forged, false, false, SenderProof.Unknown)]
    [InlineData(Good, true, true, SenderProof.None)]
    public void The_proof_of_a_sender(string? authentication, bool own, bool gmail, SenderProof proof) => Assert.Equal(proof, SenderAddress.ProofOf(Shop, authentication, own, gmail));
}
