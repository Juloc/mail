using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Base.Web;
using Mail.Data.Mailbox;

namespace Mail.Compose;

/// <summary>The fields of a mail being written, the same on the page <c>/compose</c> and in the writing window. The window's names start with <c>w</c>: a list behind it has fields of its own (the filter's "from" and "to").</summary>
internal static class ComposeFields
{
    public static string TitleKey(string mode) => mode switch
    {
        ComposeRequest.Forward => "compose.title.forward",
        ComposeRequest.Draft => "compose.title.draft",
        ComposeRequest.New => "compose.title",
        _ => "compose.title.reply",
    };

    public static List<IComponent> Of(FormState state, string p, IReadOnlyList<FromChoice>? accounts, Guid? account, string to, string cc, string bcc, string subject, string text, string? start = null)
    {
        var choices = accounts ?? [];
        // "Von" only when the person has more than one account
        IComponent sender = choices.Count > 1
            ? new FormSelect(p + "account", "compose.from", state, [.. choices.Select(a => new Choice(a.Id.ToString("D"), "compose.from", Text: a.Label))], account?.ToString("D") ?? "")
            : new El(Tag.Div);
        var toField = new FormControl(p + "to", "compose.to", state, start: to).Hints("off", "email");
        var textField = new FormControl(p + "text", "compose.text", state, ControlKind.Multiline, maxLength: ComposeChecks.MaxText, start: text).Rows(6);
        if (start == "to") toField.First();
        if (start == "text") textField.First();
        var more = new FoldCard("compose.more",
            new FormControl(p + "cc", "compose.cc", state, start: cc),
            new FormControl(p + "bcc", "compose.bcc", state, start: bcc)) { Quiet = true, Open = cc.Length > 0 || bcc.Length > 0 };
        return
        [
            sender,
            toField,
            more,
            new FormControl(p + "subject", "compose.subject", state, maxLength: 300, start: subject),
            textField,
        ];
    }
}

/// <summary>The chosen files of a form's file field (base's file pick: this device and, when connected, the Files app), read whole; an empty chooser is nothing.</summary>
internal static class ComposeFiles
{
    public static async ValueTask<Result<List<OutgoingFile>>> ReadAsync(PickedFiles picked, PageContext c, FormData form, string name)
    {
        var ct = c.Request.HttpContext.RequestAborted;
        var read = await picked.ReadAsync(c.Request, form, name, c.Caller!, ct);
        if (!read.Ok) return read.Error!;
        var files = new List<OutgoingFile>();
        try
        {
            long total = 0;
            foreach (var f in read.Value)
            {
                total += f.Size;
                if (files.Count >= ComposeChecks.MaxFiles || total > ComposeChecks.MaxFileBytes) return Error.Invalid("mail.files_invalid", "Too many or too large files.");
                var buffer = new MemoryStream((int)f.Size);
                await f.Stream.CopyToAsync(buffer, ct);
                files.Add(new OutgoingFile(Drafting.CleanName(f.Name), string.IsNullOrWhiteSpace(f.Type) ? "application/octet-stream" : f.Type, buffer.ToArray()));
            }
        }
        finally
        {
            foreach (var f in read.Value) await f.DisposeAsync();
        }
        return files;
    }
}

/// <summary>Writes nothing: asks for the script that opens a link to <c>/compose</c> in the writing window over the page, and that looks after the window (ComposeLinks.js).</summary>
public sealed class ComposeScripts : IComponent
{
    public void Write(ref Html h) => h.Use("p/ComposeLinks.js");
}
