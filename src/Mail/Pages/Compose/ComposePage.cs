using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Base.Web;
using Mail.Components;
using Mail.Data.Mailbox;
using Mail.Outbox;

namespace Mail.Compose;

/// <summary>
/// Write, answer or forward a mail (slice F). <c>/compose</c> is empty; <c>?reply=UID&amp;folder=ID</c> answers, with <c>&amp;all=1</c> it answers all; <c>?forward=UID&amp;folder=ID</c> forwards; <c>?mail=ID&amp;mode=reply|all|forward</c> names the mail by its lasting id (the reading page). "Senden" queues the mail
/// (<see cref="QueueSend"/>) and leads to the inbox with the toast "Wird gesendet · Rückgängig"; the toast's Undo is <see cref="ComposeUndoPage"/>. "Entwurf" saves it to the mailbox's drafts. Files are sent with the form (script sets it
/// to multipart, see ComposePage.js); the page takes up to <see cref="ComposeChecks.MaxFileBytes"/> of them and checks size, name and type itself (SEC-04).
/// <c>?outbox=ID</c> opens a mail that did not leave (DECISIONS 38): filled from the person's own outbox row, with the reason above; "Senden" queues it anew, "Entwurf" moves it to the drafts, "Verwerfen" asks first
/// (<see cref="ComposeDiscardPage"/>).
/// </summary>
// The budget is declared because the compose model (an Execute service) asks the account store for the person's accounts, which takes its own connection (PERF-02): one extra trip, no more calls.
[Page("/compose", "mail.write", MaxBody = 26 * 1024 * 1024), Budget(Calls = 3, Trips = 4)]
public sealed class ComposePage(TextCatalog texts, Zones zones, ComposeModel model, QueueSend queue, SaveDraft saveDraft, ReadOutboxMail readOutbox, RequeueSend requeue, SaveOutboxDraft outboxDraft, TrashOldDraft trash, PickedFiles picked, WindowPosts window) : Page
{
    private OutboxView? _outbox;
    private const string FormId = "compose";
    private ComposeDraft _draft = new([], [], "", "", null);
    private string _mode = ComposeRequest.New, _action = "/compose";
    private Guid? _account;
    private FormData? _asked;

    internal static string ModeOf(PageContext c, out string? folder, out uint uid, out string? mail)
    {
        folder = c.Query("folder") is { Length: > 0 and <= 200 } f ? f : "INBOX";
        uid = 0;
        // from the reading page: the mail by its lasting id, ?mail=ID&mode=reply|all|forward
        if (c.Query("draft") is { Length: > 0 and <= 200 } draft)
        {
            mail = draft;
            return ComposeRequest.Draft;
        }
        mail = c.Query("mail") is { Length: > 0 and <= 200 } id ? id : null;
        if (mail is not null) return c.Query("mode") is ComposeRequest.ReplyAll or ComposeRequest.Forward ? c.Query("mode")! : ComposeRequest.Reply;
        if (uint.TryParse(c.Query("forward"), out uid)) return ComposeRequest.Forward;
        if (uint.TryParse(c.Query("reply"), out uid)) return c.Query("all") == "1" ? ComposeRequest.ReplyAll : ComposeRequest.Reply;
        return ComposeRequest.New;
    }

    /// <summary>The request with the person's language and time zone, for the line over the quoted text.</summary>
    internal static ComposeRequest Spoken(PageContext c, TextCatalog texts, Zones zones, ComposeRequest request) =>
        request with { Words = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage.ToString()), Zone = zones.For(c.Caller) };

    public override async ValueTask Load(PageContext c)
    {
        _action = c.Here;
        if (c.Query("outbox") is { } asked)
        {
            if (!Guid.TryParse(asked, out var row)) { c.Fail(Error.NotFound("mail.outbox_gone", "This mail is not waiting any more.")); return; }
            var read = await c.Run(readOutbox, row);
            if (!read.Ok) { c.Fail(read.Error!); return; }
            _outbox = read.Value;
            _draft = new ComposeDraft(_outbox.To, _outbox.Cc, _outbox.Subject, _outbox.Text, null, _outbox.Accounts, _outbox.AccountId);
            return;
        }
        _mode = ModeOf(c, out var folder, out var uid, out var mail);
        _account = Guid.TryParse(c.Query("account"), out var account) ? account : null;       // the account of the mail answered; none: the first by name
        var result = await c.Run(model, Spoken(c, texts, zones, new ComposeRequest(_mode, folder, uid, _account, mail)));
        if (!result.Ok)
        {
            // the mail to answer or the draft has left, or the mailbox does not answer: the inbox says so
            if (result.Error!.Code == "mail.not_found") c.Redirect(Mail.Places.Gone.To("/", Mail.Places.Gone.Mail));
            else if (result.Error.Kind == ErrorKind.BadGateway) c.Redirect(Mail.Places.Gone.To("/", Mail.Places.Gone.NoAnswer));
            else c.Fail(result.Error);
            return;
        }
        _draft = result.Value;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        _action = c.Here;
        if (c.Query("w") is { } step)          // the writing window's own posts
        {
            var answer = await window.PostAsync(c, form, step);
            if (step == "discard" && form.Get("sure") != "1")
            {
                _asked = form;
                c.ShowWindow();          // the page under the question loads again when it is closed: the window stays as it was
            }
            return answer;
        }
        _mode = ModeOf(c, out var folder, out var uid, out var mail);
        var chosen = await ComposeFiles.ReadAsync(picked, c, form, "files");
        if (!chosen.Ok) return PageResult.Again(chosen.Error!);
        var files = chosen.Value;
        // a page without the window: what ties the answer to its conversation travels in the form
        var answered = ThreadIds.Clean(form.Get("irt"));
        var references = ThreadIds.Cut(form.Get("refs").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        // the files of the mail forwarded or of the draft opened that the person kept: read again from the mailbox, the form holds only their places
        if (form.Get("carried") == "1")
        {
            var account = Guid.TryParse(c.Query("account"), out var of) ? of : (Guid?)null;
            var original = await c.Run(model, new ComposeRequest(_mode, folder, uid, account, mail) { WithFiles = true });
            if (!original.Ok) return PageResult.Again(original.Error!);
            var keep = form.GetAll("files.keep").Select(v => int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var i) ? i : -1).ToHashSet();
            files.InsertRange(0, original.Value.Files.Where((_, i) => keep.Contains(i)));
        }
        if (files.Count > ComposeChecks.MaxFiles || files.Sum(f => (long)f.Data.Length) > ComposeChecks.MaxFileBytes) return PageResult.Again(Error.Invalid("mail.files_invalid", "Too many or too large files."));
        // a draft that was opened goes to the trash once it is sent or saved anew
        OldDraft? old = _mode == ComposeRequest.Draft && Guid.TryParse(c.Query("account"), out var home) ? new OldDraft(home, mail!) : null;
        var input = new ComposeInput(ComposeChecks.Split(form.Get("to")), ComposeChecks.Split(form.Get("cc")), ComposeChecks.Split(form.Get("bcc")), form.Get("subject").Trim(), form.Get("text"), answered, files, Guid.TryParse(form.Get("account"), out var from) ? from : null) with { Key = Guid.TryParse(form.Get("key"), out var key) && key != Guid.Empty ? key : null, References = references };
        if (Guid.TryParse(c.Query("outbox"), out var row))
        {
            var keep = form.GetAll("files.keep").Select(v => int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var i) ? i : -1).Where(i => i >= 0).Distinct().ToList();
            var edit = new OutboxEdit(row, input, keep);
            if (form.Get("act") == "send")
            {
                var again = await c.Run(requeue, edit);
                return again.Ok ? Queued(again.Value) : Failed(again.Error!);
            }
            var moved = await c.Run(outboxDraft, edit);
            return moved.Ok ? PageResult.Redirect("/", "hint.draft_saved") : Failed(moved.Error!);
        }
        // anything but "send" (also a send by Enter without a pressed button) only saves a draft: nothing leaves by mistake
        if (form.Get("act") == "send")
        {
            var sent = await c.Run(queue, input);
            if (!sent.Ok) return PageResult.Again(sent.Error!);
            if (old is not null) await c.Run(trash, old);
            return Queued(sent.Value);
        }
        var saved = await c.Run(saveDraft, input);
        if (!saved.Ok) return PageResult.Again(saved.Error!);
        if (old is not null) await c.Run(trash, old);
        return PageResult.Redirect("/", "hint.draft_saved");
    }

    internal static PageResult Queued(Guid id, string next = "/") => PageResult.Redirect(next, "hint.sending", action: new HintAction(UndoAddress(id, next), "common.undo", Post: true));

    // "Rückgängig" leads back to the page the person wrote from; base's toast keeps its link in a cookie of 400 characters, so a very long way back is left out
    private static string UndoAddress(Guid id, string next)
    {
        var plain = $"/compose/{id}/undo";
        var back = plain + "?next=" + Uri.EscapeDataString(next);
        return next == "/" || back.Length > 300 ? plain : back;
    }

    /// <summary>A row that is gone or not the person's is "not found"; anything else shows the form again with what was typed.</summary>
    private static PageResult Failed(Error error) => error.Kind == ErrorKind.NotFound && error.Code == "mail.outbox_gone" ? PageResult.Fail(error) : PageResult.Again(error);

    public override void Define(PageBody page)
    {
        // the window's "Verwerfen" of something typed asks here
        if (_asked is not null) { page.Title("compose.discard_title").AddDialog(DiscardQuestion.Of(_asked)); return; }
        page.Title(ComposeFields.TitleKey(_mode)).Back("/").Layout("narrow stack");
        if (_outbox is { Sending: true })
        {
            page.Add(new Notice("warn", new T("outbox.sending")));          // in the worker's hands: nothing to change
            return;
        }
        if (_outbox is { Reason: { } reason })
            page.Add(new Notice("danger", _outbox.NextTry is { } next ? [new T("outbox.reason." + reason), new NextTryText(next)] : [new T("outbox.reason." + reason)]));
        if (_draft.LeftOut > 0) page.Add(Notice.Warn(new LeftOutText(_draft.LeftOut)));
        var fields = ComposeFields.Of(Form, "", _draft.Accounts, _draft.AccountId, string.Join(", ", _draft.To), string.Join(", ", _draft.Cc), string.Join(", ", _outbox?.Bcc ?? _draft.Bcc), _draft.Subject, _draft.Text);
        fields.Insert(0, new HiddenField("key", Ids.New().ToString("D")));
        // a reply that goes elsewhere than to the sender says so right under "An"
        if (_draft.InsteadOf is { } from)
            fields.Insert(3, new Muted(new Say("compose.reply_to", ("to", Shown.Of(string.Join(", ", _draft.To))), ("from", Shown.Of(from)))));
        if (_draft.InReplyTo is { } irt) fields.Add(new HiddenField("irt", irt));
        if (_draft.References.Count > 0) fields.Add(new HiddenField("refs", string.Join(' ', _draft.References)));
        // the files that stay with the row of the outbox, or come with the forwarded mail or the draft, as chips; a cross leaves one out
        List<HeldFile> held = [];
        if (_outbox is { Files.Count: > 0 })
            held = [.. _outbox.Files.Select((name, i) => new HeldFile(i.ToString(CultureInfo.InvariantCulture), name, _outbox.FileSizes[i]))];
        else if (_draft.FileNames.Count > 0)
        {
            fields.Add(new HiddenField("carried", "1"));
            held = [.. _draft.FileNames.Select((name, i) => new HeldFile(i.ToString(CultureInfo.InvariantCulture), name, _draft.FileSizes[i]))];
        }
        fields.Add(FilePick.Field("files", "compose.attach", held, multiple: true));
        page.Add(new Card(null, new Form(_action, [.. fields]) { Id = FormId, Multipart = true }));
        page.Add(new ComposeScripts());
        // PC: Verwerfen, Entwurf and Senden stand in the page head; phone: the action pill. The first button of the form is the draft, so a stray Enter never sends.
        page.Add(new ActionBar(null, null,
            _outbox is { } row
                ? new LinkButton($"/compose/{row.Id}/discard", "compose.discard", ButtonKind.Quiet) { IconName = Ic.Trash, Dialog = true }
                : new LinkButton("/", "compose.discard", ButtonKind.Quiet) { IconName = Ic.Trash, Back = true },
            new Button("compose.draft", ButtonKind.Quiet) { FormId = FormId, Name = "act", Value = "draft", IconName = Ic.Edit },
            new Button("compose.send", ButtonKind.Primary) { FormId = FormId, Name = "act", Value = "send", IconName = Ic.Send })
        { Pill = true, InHeadWide = true });
    }
}

/// <summary>When the worker tries next, in the person's time.</summary>
internal sealed class NextTryText(DateTimeOffset next) : IComponent
{
    public void Write(ref Html h)
    {
        h.Text(" "); h.T("outbox.next_try", "date", h.StampText(next));
    }
}

/// <summary>The files of a forwarded mail that do not go along.</summary>
internal sealed class LeftOutText(int files) : IComponent
{
    public void Write(ref Html h) => h.Plural("compose.left_out", files);
}

/// <summary>"Verwerfen" of a mail of the outbox: one short question, then the row goes. Another person's is "not found".</summary>
[Page("/compose/{id:guid}/discard", "mail.write", MaxBody = 4096)]
public sealed class ComposeDiscardPage(ReadOutboxMail read, DiscardOutbox discard) : Page
{
    private Guid _id;

    public override async ValueTask Load(PageContext c)
    {
        _id = c.RouteGuid("id") ?? Guid.Empty;
        var r = await c.Run(read, _id);
        if (!r.Ok) c.Fail(r.Error!);
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var done = await c.Run(discard, c.RouteGuid("id") ?? Guid.Empty);
        if (done.Ok) return PageResult.Redirect("/", "hint.discarded");
        return done.Error!.Kind == ErrorKind.NotFound ? PageResult.Fail(done.Error!) : PageResult.Again(done.Error!);
    }

    public override void Define(PageBody page) =>
        page.Title("compose.discard_title").AddDialog(new ConfirmDialog("compose.discard_title", [new Muted("compose.discard_text")], "compose.discard", $"/compose/{_id}/discard", $"/compose?outbox={_id}", problem: Form.Problem));
}

/// <summary>The Undo of the toast "Wird gesendet": the waiting mail is deleted (<see cref="UndoSend"/>) and nothing leaves. Only the person's own mail, only before the delay is over and before a try; anything else is 404. No page of its own (a get answers 405).</summary>
[Page("/compose/{id:guid}/undo", "mail.write", PostOnly = true, MaxBody = 4096)]
public sealed class ComposeUndoPage(TakeBackSend undo) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(undo, c.RouteGuid("id") ?? Guid.Empty);
        var next = Mail.Places.ReturnTo.Next(c.Query("next"));
        // too late is an everyday thing, said on the page the person is on; another person's mail answers the same and nothing changes
        if (!result.Ok) return result.Error!.Code == "mail.undo_gone" ? PageResult.Redirect(next, "hint.send_gone") : PageResult.From(result.Error);
        if (!result.Value) return PageResult.Redirect(next, "hint.send_undone");
        c.ShowWindow();
        return PageResult.Redirect(next, "hint.send_taken_back");
    }
}
