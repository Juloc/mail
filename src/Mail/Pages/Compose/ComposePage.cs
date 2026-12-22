using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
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
public sealed class ComposePage(ComposeModel model, QueueSend queue, SaveDraft saveDraft, ReadOutboxMail readOutbox, RequeueSend requeue, SaveOutboxDraft outboxDraft) : Page
{
    private OutboxView? _outbox;
    private const string FormId = "compose";
    private ComposeDraft _draft = new([], [], "", "", null);
    private string _mode = ComposeRequest.New, _action = "/compose";
    private Guid? _account;

    private static string ModeOf(PageContext c, out string? folder, out uint uid, out string? mail)
    {
        folder = c.Query("folder") is { Length: > 0 and <= 200 } f ? f : "INBOX";
        uid = 0;
        // from the reading page: the mail by its lasting id, ?mail=ID&mode=reply|all|forward
        mail = c.Query("mail") is { Length: > 0 and <= 200 } id ? id : null;
        if (mail is not null) return c.Query("mode") is ComposeRequest.ReplyAll or ComposeRequest.Forward ? c.Query("mode")! : ComposeRequest.Reply;
        if (uint.TryParse(c.Query("forward"), out uid)) return ComposeRequest.Forward;
        if (uint.TryParse(c.Query("reply"), out uid)) return c.Query("all") == "1" ? ComposeRequest.ReplyAll : ComposeRequest.Reply;
        return ComposeRequest.New;
    }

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
        var result = await c.Run(model, new ComposeRequest(_mode, folder, uid, _account, mail));
        if (!result.Ok) { c.Fail(result.Error!); return; }
        _draft = result.Value;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        _action = c.Here;
        _mode = ModeOf(c, out _, out _, out _);
        var files = new List<OutgoingFile>();
        long total = 0;
        foreach (var f in c.Request.Form.Files)
        {
            if (f.Length == 0) continue;          // the chooser was left empty
            total += f.Length;
            if (files.Count >= ComposeChecks.MaxFiles || total > ComposeChecks.MaxFileBytes) return PageResult.Again(Error.Invalid("mail.files_invalid", "Too many or too large files."));
            await using var stream = f.OpenReadStream();
            var buffer = new MemoryStream((int)f.Length);
            await stream.CopyToAsync(buffer, c.Request.HttpContext.RequestAborted);
            files.Add(new OutgoingFile(CleanName(f.FileName), string.IsNullOrWhiteSpace(f.ContentType) ? "application/octet-stream" : f.ContentType, buffer.ToArray()));
        }
        var input = new ComposeInput(ComposeChecks.Split(form.Get("to")), ComposeChecks.Split(form.Get("cc")), ComposeChecks.Split(form.Get("bcc")), form.Get("subject").Trim(), form.Get("text"), null, files, Guid.TryParse(form.Get("account"), out var from) ? from : null) with { Key = Guid.TryParse(form.Get("key"), out var key) && key != Guid.Empty ? key : null };
        if (Guid.TryParse(c.Query("outbox"), out var row))
        {
            var keep = form.GetAll("keep").Select(v => int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var i) ? i : -1).Where(i => i >= 0).Distinct().ToList();
            var edit = new OutboxEdit(row, input, keep);
            if (form.Get("act") == "send")
            {
                var again = await c.Run(requeue, edit);
                return again.Ok ? Queued(again.Value) : Failed(again.Error!);
            }
            var moved = await c.Run(outboxDraft, edit);
            return moved.Ok ? PageResult.Redirect("/drafts", "hint.draft_saved") : Failed(moved.Error!);
        }
        // anything but "send" (also a send by Enter without a pressed button) only saves a draft: nothing leaves by mistake
        if (form.Get("act") == "send")
        {
            var sent = await c.Run(queue, input);
            return sent.Ok ? Queued(sent.Value) : PageResult.Again(sent.Error!);
        }
        var saved = await c.Run(saveDraft, input);
        return saved.Ok ? PageResult.Redirect("/drafts", "hint.draft_saved") : PageResult.Again(saved.Error!);
    }

    private static PageResult Queued(Guid id) => PageResult.Redirect("/", "hint.sending", action: new HintAction($"/compose/{id}/undo", "common.undo", Post: true));

    /// <summary>A row that is gone or not the person's is "not found"; anything else shows the form again with what was typed.</summary>
    private static PageResult Failed(Error error) => error.Kind == ErrorKind.NotFound && error.Code == "mail.outbox_gone" ? PageResult.Fail(error) : PageResult.Again(error);

    private static string CleanName(string? name)
    {
        var n = new string([.. Path.GetFileName(name ?? "").Where(ch => !char.IsControl(ch))]).Trim();
        return n.Length == 0 ? "file" : n.Length > 200 ? n[..200] : n;
    }

    public override void Define(PageBody page)
    {
        page.Title(_mode switch { ComposeRequest.Forward => "compose.title.forward", ComposeRequest.New => "compose.title", _ => "compose.title.reply" }).Back("/").Layout("narrow stack");
        if (_outbox is { Sending: true })
        {
            page.Add(new Notice("warn", new T("outbox.sending")));          // in the worker's hands: nothing to change
            return;
        }
        if (_outbox is { Reason: { } reason })
            page.Add(new Notice("danger", _outbox.NextTry is { } next ? [new T("outbox.reason." + reason), new NextTryText(next)] : [new T("outbox.reason." + reason)]));
        if (_draft.LeftOut > 0) page.Add(Notice.Warn(new LeftOutText(_draft.LeftOut)));
        var more = new FoldCard("compose.more",
            new FormControl("cc", "compose.cc", Form, start: string.Join(", ", _draft.Cc)),
            new FormControl("bcc", "compose.bcc", Form, start: string.Join(", ", _outbox?.Bcc ?? []))) { Open = _draft.Cc.Count > 0 || _outbox?.Bcc.Count > 0 };
        var choices = _draft.Accounts ?? [];
        // "Von" only when the person has more than one account
        IComponent sender = choices.Count > 1
            ? new FormSelect("account", "compose.from", Form, [.. choices.Select(a => new Choice(a.Id.ToString("D"), "compose.from", Text: a.Label))], _draft.AccountId?.ToString("D") ?? "")
            : new El(Tag.Div);
        List<IComponent> fields =
        [
            new HiddenField("key", Ids.New().ToString("D")),
            sender,
            new FormControl("to", "compose.to", Form, start: string.Join(", ", _draft.To)).Hints("off", "email").Hint("compose.to_hint"),
            more,
            new FormControl("subject", "compose.subject", Form, maxLength: 300, start: _draft.Subject),
            new FormControl("text", "compose.text", Form, ControlKind.Multiline, maxLength: ComposeChecks.MaxText, start: _draft.Text),
        ];
        // a reply that goes elsewhere than to the sender says so right under "An"
        if (_draft.InsteadOf is { } from)
            fields.Insert(fields.IndexOf(more), new Muted(new Say("compose.reply_to", ("to", Shown.Of(string.Join(", ", _draft.To))), ("from", Shown.Of(from)))));
        // the files that stay with the row of the outbox; unticked they are left out
        if (_outbox is { Files.Count: > 0 })
        {
            fields.Add(new CheckList("keep", "compose.kept_files", Form, [.. _outbox.Files.Select((name, i) => new CheckRow(i.ToString(CultureInfo.InvariantCulture), null, On: true, Text: name))]));
            fields.Add(new Muted("compose.kept_hint"));
        }
        fields.Add(new AttachField());
        page.Add(new Card(null, new Form(_action, [.. fields]) { Id = FormId }));
        // PC: Verwerfen, Entwurf and Senden stand in the page head; phone: the action pill. The first button of the form is the draft, so a stray Enter never sends.
        page.Add(new ActionBar(null, null,
            _outbox is { } row
                ? new LinkButton($"/compose/{row.Id}/discard", "compose.discard", ButtonKind.Quiet) { IconName = Ic.Trash, Dialog = true }
                : new LinkButton("/", "compose.discard", ButtonKind.Quiet) { IconName = Ic.Trash },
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
public sealed class ComposeUndoPage(UndoSend undo) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(undo, c.RouteGuid("id") ?? Guid.Empty);
        return result.Ok ? PageResult.Redirect("/", "hint.send_undone") : PageResult.From(result.Error!);
    }
}

/// <summary>
/// The attachments: a plain file input of the form (named "files") in base's field (label above, the browser draws the chooser and the chosen names). Base has no file field for a form of other fields (its <c>FileDrop</c> is a form
/// of its own and forms do not nest), so this is the one input; the form's <c>enctype</c> is set by ComposePage.js.
/// </summary>
internal sealed class AttachField : IComponent
{
    private static readonly Attr FormOf = Attr.Of("form"), Multiple = Attr.Of("multiple");

    public void Write(ref Html h)
    {
        h.Open(Tag.Div); h.Class("field"u8);
        h.Open(Tag.Label); h.Set(Attr.For, "compose-files"); h.T("compose.attach"); h.Close(Tag.Label);
        h.Open(Tag.Input); h.Set(Attr.Id, "compose-files"); h.Set(Attr.Type, "file"); h.Set(Attr.NameOf, "files"); h.Set(FormOf, "compose"); h.Flag(Multiple);
        h.Close(Tag.Div);
    }
}
