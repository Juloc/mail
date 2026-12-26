using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Base.Web;
using Mail.Components;
using Mail.Data.Mailbox;

namespace Mail.Compose;

/// <summary>
/// The writing window over the app (base's floating window, decision 930): while the person has a mail open in it, the server writes it on every page, finished, so it stays through every click. It asks one question a page.
/// </summary>
public sealed class OpenWriting(ReadWriting read, WritingOwners owners, IHttpContextAccessor http, TextCatalog texts) : IFloatWindow
{
    public const string Address = "/compose";

    public async ValueTask<FloatWindow?> OpenFor(RequestScope scope, Caller caller, CancellationToken ct)
    {
        if (!owners.Has(caller.UserId)) return null;          // nothing is being written: no question to the database
        var result = await scope.Run(read, default(None), ct);
        if (!result.Ok) return null;
        if (!result.Value.Open) { owners.Remove(caller.UserId); return null; }
        var view = result.Value;
        var request = http.HttpContext?.Request;
        var here = request is null ? "/" : RequestChecks.LocalOrNull(request.Path.ToUriComponent() + request.QueryString.ToUriComponent()) ?? "/";
        var words = texts.For(caller.Language, request?.Headers.AcceptLanguage.ToString());
        return new FloatWindow
        {
            Key = view.Key.ToString("N"),
            TitleKey = ComposeFields.TitleKey(view.Mode),
            BarTitle = BarTitle(words, view),
            Subtitle = view.Subject.Length == 0 ? null : Shown.Of(view.Subject),
            Body = new WindowBody(view, here),
            FormId = WindowBody.FormId,
            SaveHref = Address + "?w=save",
            CloseHref = Address + "?w=close",
            PageHref = Address,
            // the writing is kept on the server and follows the person to every device: there it is the bar, never a window over the page; a phone shows it large only where it was brought up
            ShrunkUnlessAsked = true,
            Actions =
            [
                new("compose.send", Ic.Send, WindowActionKind.Main) { Action = Address + "?w=send" },
                new("compose.attach_short", Ic.Paperclip) { PickField = "wfiles" },
                new("compose.discard", Ic.Trash, WindowActionKind.Quiet) { Action = Address + "?w=discard", Dialog = true },
            ],
        };
    }

    // the first line of the shrunk window: whom the mail is for, else that it is a new one
    internal static string BarTitle(TextSet words, WritingView view)
    {
        string Text(string key) => System.Net.WebUtility.HtmlDecode(System.Text.Encoding.UTF8.GetString(words.Get(key)));
        var to = ComposeChecks.Split(view.To);
        if (to.Count == 0) return Text("compose.title");
        // the first recipient's name as the field holds it, else the address
        return Text("compose.bar").Replace("{name}", MimeKit.MailboxAddress.TryParse(to[0], out var first) && !string.IsNullOrEmpty(first.Name) ? first.Name : ComposeChecks.AddressOf(to[0]));
    }
}

/// <summary>The form of the window. Its plain submit (Enter) saves, so nothing leaves by mistake; "Senden" and "Verwerfen" name their own address.</summary>
internal sealed class WindowBody(WritingView view, string here) : IComponent
{
    public const string FormId = "compose-window";

    public void Write(ref Html h)
    {
        if (view.Problem is { } problem) Notice.Danger(problem).Write(ref h);
        if (view.LeftOut > 0) Notice.Warn(new LeftOutText(view.LeftOut)).Write(ref h);
        // a reply starts in the text, at its very top; what has no recipient yet (a new mail, a forward, a draft without one) in "An"
        var start = view.Mode is ComposeRequest.New or ComposeRequest.Forward || view.Mode == ComposeRequest.Draft && view.To.Length == 0 ? "to" : "text";
        var fields = ComposeFields.Of(FormState.Empty, "w", view.Accounts, view.AccountId, view.To, view.Cc, view.Bcc, view.Subject, view.Text, start);
        fields.Insert(0, new HiddenField("wkey", view.Key.ToString("D")));
        fields.Insert(1, new HiddenField("wnext", here));          // not "next": base's close button posts that name with the same form
        // what the window offered to keep: a file that was not offered (added since) is never taken out by an old form
        foreach (var file in view.Files) fields.Add(new HiddenField("wkept", file.Key));
        fields.Add(FilePick.Field("wfiles", "compose.attach", [.. view.Files.Select(f => new HeldFile(f.Key, f.Name, f.Size))], multiple: true, bare: true));
        new ComposeScripts().Write(ref h);
        new Form(OpenWriting.Address + "?w=save", [.. fields]) { Id = FormId, Multipart = true }.Write(ref h);
    }
}

/// <summary>What the window's buttons post (to <c>/compose?w=…</c>): save, send, close and throw away. Each step keeps what was typed first; a step that fails says so in the window, which stays.</summary>
public sealed class WindowPosts(SaveWriting save, SendWriting send, CloseWriting close, DiscardWriting discard, WritingChanged changed, NoteWriting note, TrashOldDraft trash, PickedFiles picked)
{
    public async ValueTask<PageResult> PostAsync(PageContext c, FormData form, string step)
    {
        // the window's buttons carry the form's "wnext"; the question before "Verwerfen" and base's close button send "next"
        var next = RequestChecks.LocalOrNull(form.GetAll("wnext").FirstOrDefault() ?? form.GetAll("next").FirstOrDefault()) ?? "/";
        if (!Guid.TryParse(form.Get("wkey"), out var key)) return PageResult.Redirect(next);
        if (step == "discard" && form.Get("sure") == "1") return await DiscardAsync(c, key, next);

        var kept = await SaveAsync(c, form, key);
        if (!kept.Ok) return await FailAsync(c, key, kept.Error!, next, step);
        // a post the person waits for keeps the window in front (files chosen, Enter): the page comes back with it as it was
        if (step == "save" && !c.Request.Headers.ContainsKey(FloatWindows.SaveHeader)) c.ShowWindow();
        switch (step)
        {
            case "send":
                var sent = await c.Run(send, key);
                if (!sent.Ok) return await FailAsync(c, key, sent.Error!, next, step);
                if (sent.Value.Draft is { } old) await c.Run(trash, old);
                return ComposePage.Queued(sent.Value.Outbox, next);
            case "close":
                var closed = await c.Run(close, key);
                if (!closed.Ok) return await FailAsync(c, key, closed.Error!, next, step);
                return closed.Value ? PageResult.Redirect(next, "hint.draft_saved") : PageResult.Redirect(next);
            case "discard":
                var typed = await c.Run(changed, key);
                if (typed.Ok && typed.Value) return PageResult.Render();
                return await DiscardAsync(c, key, next);
            default:
                return PageResult.Redirect(next);
        }
    }

    private async ValueTask<Result<None>> SaveAsync(PageContext c, FormData form, Guid key)
    {
        var files = await ComposeFiles.ReadAsync(picked, c, form, "wfiles");
        if (!files.Ok) return files.Error!;
        var kept = form.GetAll("wfiles" + FilePick.KeepSuffix).ToHashSet(StringComparer.Ordinal);
        var removed = form.GetAll("wkept").Where(k => !kept.Contains(k)).ToList();
        return await c.Run(save, new WritingEdit(key, Guid.TryParse(form.Get("waccount"), out var from) ? from : null, form.Get("wto"), form.Get("wcc"), form.Get("wbcc"), form.Get("wsubject"), form.Get("wtext"), removed, files.Value));
    }

    private async ValueTask<PageResult> DiscardAsync(PageContext c, Guid key, string next)
    {
        var gone = await c.Run(discard, key);
        if (!gone.Ok) return PageResult.Redirect(next);
        if (gone.Value is { } old) await c.Run(trash, old);
        return PageResult.Redirect(next, "hint.discarded");
    }

    // the window stays, open, and says why
    private async ValueTask<PageResult> FailAsync(PageContext c, Guid key, Error error, string next, string step)
    {
        // the background save wants to know that nothing was kept, so the window says so
        if (step == "save" && c.Request.Headers.ContainsKey(FloatWindows.SaveHeader)) return PageResult.Fail(error);
        if (error.Code == "mail.writing_gone") return PageResult.Redirect(next);
        await c.Run(note, (key, Problem(error)));
        c.ShowWindow();
        return PageResult.Redirect(next);
    }

    private static string Problem(Error error)
    {
        if (error.Fields is { } empty && empty.GetValueOrDefault("to") == ComposeChecks.ToMissing) return "form.error." + ComposeChecks.ToMissing;
        if (error.Fields is { } fields && (fields.ContainsKey("to") || fields.ContainsKey("cc") || fields.ContainsKey("bcc"))) return "compose.problem.address";
        return error.Code is "mail.files_invalid" or "mail.server_failed" or "mail.not_connected" or "mail.writing_not_kept" ? "err." + error.Code : "compose.problem.failed";
    }
}

/// <summary>"Verwerfen" of something typed: the one question, at the window's own address, where the window itself is not drawn over it.</summary>
internal static class DiscardQuestion
{
    public static ConfirmDialog Of(FormData form)
    {
        var next = RequestChecks.LocalOrNull(form.GetAll("wnext").FirstOrDefault()) ?? "/";
        return new ConfirmDialog("compose.discard_title", [new Muted("compose.discard_text")], "compose.discard", OpenWriting.Address + "?w=discard", next)
        { Fields = [new HiddenField("sure", "1"), new HiddenField("wkey", form.Get("wkey")), new HiddenField("wnext", next)] };      // inside the question's form: beside it they are never posted
    }
}

/// <summary>
/// A click on "Neue Mail", "Antworten", "Weiterleiten" or a draft: the mail goes into the writing window and the page the person was on comes back with it (the script reloads it, so it stays where it was). Without script the
/// link leads to <c>/compose</c>, as ever. <c>next</c> is the page to come back to.
/// </summary>
[Page("/compose/open", "mail.write", PostOnly = true, MaxBody = 4096)]
public sealed class ComposeOpenPage(StartWriting start, TextCatalog texts, Zones zones) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var next = RequestChecks.LocalOrNull(form.Get("next")) ?? "/";
        var mode = ComposePage.ModeOf(c, out var folder, out var uid, out var mail);
        var account = Guid.TryParse(c.Query("account"), out var of) ? of : (Guid?)null;
        var request = ComposePage.Spoken(c, texts, zones, new ComposeRequest(mode, folder, uid, account, mail));
        var result = await c.Run(start, new StartRequest(request, string.Join('|', mode, account, mail, mode == ComposeRequest.New ? "" : folder, uid)));
        c.ShowWindow();
        if (!result.Ok) return PageResult.Redirect(next, result.Error!.Code == "mail.writing_not_kept" ? "hint.writing_not_kept" : "hint.writing_failed");
        return result.Value.KeptFirst ? PageResult.Redirect(next, "hint.writing_kept_first") : PageResult.Redirect(next);
    }
}

/// <summary>The people the address field suggests (at most 8), as a list a script reads; only the caller's own mail is asked.</summary>
[Part("/compose/people", "mail.write")]
public sealed class PeoplePart(SuggestPeople suggest) : Part
{
    private PersonHint[] _people = [];

    public override async ValueTask Load(PageContext c)
    {
        var result = await c.Run(suggest, c.Query("q") ?? "");
        if (!result.Ok) { c.Fail(result.Error!); return; }
        _people = result.Value;
    }

    public override IComponent Define() => new List(_people);

    private sealed class List(PersonHint[] people) : IComponent
    {
        public void Write(ref Html h)
        {
            h.Open(Tag.Datalist);
            foreach (var p in people)
            {
                h.Open(Tag.Option); h.Set(Attr.Value, p.Address); h.Text(Shown.Of(p.Name)); h.Close(Tag.Option);
            }
            h.Close(Tag.Datalist);
        }
    }
}
