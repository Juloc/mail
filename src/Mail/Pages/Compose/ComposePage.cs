using Base.Core;
using Base.Service;
using Base.Ui;
using Mail.Data.Mailbox;

namespace Mail.Compose;

/// <summary>
/// Write, answer or forward a mail (slice F). <c>/compose</c> is empty; <c>?reply=UID&amp;folder=ID</c> answers, with <c>&amp;all=1</c> it answers all; <c>?forward=UID&amp;folder=ID</c> forwards; <c>?mail=ID&amp;mode=reply|all|forward</c> names the mail by its lasting id (the reading page). "Senden" queues the mail
/// (<see cref="QueueSend"/>) and leads to the inbox with the toast "Gesendet · Rückgängig"; the toast's Undo is <see cref="ComposeUndoPage"/>. "Entwurf" saves it to the mailbox's drafts. Files are sent with the form (script sets it
/// to multipart, see ComposePage.js); the page takes up to <see cref="ComposeChecks.MaxFileBytes"/> of them and checks size, name and type itself (SEC-04).
/// </summary>
// The budget is declared because the compose model (an Execute service) asks the account store for the person's accounts, which takes its own connection (PERF-02): one extra trip, no more calls.
[Page("/compose", "mail.write", MaxBody = 26 * 1024 * 1024), Budget(Calls = 3, Trips = 4)]
public sealed class ComposePage(ComposeModel model, QueueSend queue, SaveDraft saveDraft) : Page
{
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
        var input = new ComposeInput(ComposeChecks.Split(form.Get("to")), ComposeChecks.Split(form.Get("cc")), ComposeChecks.Split(form.Get("bcc")), form.Get("subject").Trim(), form.Get("text"), null, files, Guid.TryParse(form.Get("account"), out var from) ? from : null);
        // anything but "send" (also a send by Enter without a pressed button) only saves a draft: nothing leaves by mistake
        if (form.Get("act") == "send")
        {
            var sent = await c.Run(queue, input);
            return sent.Ok ? PageResult.Redirect("/", "hint.sent", action: new HintAction($"/compose/{sent.Value}/undo", "common.undo", Post: true)) : PageResult.Again(sent.Error!);
        }
        var saved = await c.Run(saveDraft, input);
        return saved.Ok ? PageResult.Redirect("/drafts", "hint.draft_saved") : PageResult.Again(saved.Error!);
    }

    private static string CleanName(string? name)
    {
        var n = new string([.. Path.GetFileName(name ?? "").Where(ch => !char.IsControl(ch))]).Trim();
        return n.Length == 0 ? "file" : n.Length > 200 ? n[..200] : n;
    }

    public override void Define(PageBody page)
    {
        page.Title(_mode switch { ComposeRequest.Forward => "compose.title.forward", ComposeRequest.New => "compose.title", _ => "compose.title.reply" }).Back("/").Layout("narrow stack");
        var more = new FoldCard("compose.more",
            new FormControl("cc", "compose.cc", Form, start: string.Join(", ", _draft.Cc)),
            new FormControl("bcc", "compose.bcc", Form)) { Open = _draft.Cc.Count > 0 };
        var choices = _draft.Accounts ?? [];
        // "Von" only when the person has more than one account
        IComponent sender = choices.Count > 1
            ? new FormSelect("account", "compose.from", Form, [.. choices.Select(a => new Choice(a.Id.ToString("D"), "compose.from", Text: a.Label))], _draft.AccountId?.ToString("D") ?? "")
            : new El(Tag.Div);
        page.Add(new Card(null, new Form(_action,
            sender,
            new FormControl("to", "compose.to", Form, start: string.Join(", ", _draft.To)).Hints("off", "email").Hint("compose.to_hint"),
            more,
            new FormControl("subject", "compose.subject", Form, maxLength: 300, start: _draft.Subject),
            new FormControl("text", "compose.text", Form, ControlKind.Multiline, maxLength: ComposeChecks.MaxText, start: _draft.Text),
            new AttachField())
        { Id = FormId }));
        // PC: Verwerfen, Entwurf and Senden stand in the page head; phone: the action pill. The first button of the form is the draft, so a stray Enter never sends.
        page.Add(new ActionBar(null, null,
            new LinkButton("/", "compose.discard", ButtonKind.Quiet) { IconName = Ic.Trash },
            new Button("compose.draft", ButtonKind.Quiet) { FormId = FormId, Name = "act", Value = "draft", IconName = Ic.Edit },
            new Button("compose.send", ButtonKind.Primary) { FormId = FormId, Name = "act", Value = "send", IconName = Ic.Send })
        { Pill = true, InHeadWide = true });
    }
}

/// <summary>The Undo of the toast "Gesendet": the waiting mail is deleted (<see cref="UndoSend"/>) and nothing leaves. Only the person's own mail, only before the delay is over; anything else is 404. No page of its own (a get answers 405).</summary>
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
