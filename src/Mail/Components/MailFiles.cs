using Base.Ui;
using Mail.Data.Mailbox;

namespace Mail.Components;

/// <summary>The files of a mail as base's rows: name, kind and size; each row is the download.</summary>
internal sealed class MailFiles(string start, IReadOnlyList<ThreadFile> files) : IComponent
{
    public void Write(ref Html h)
    {
        h.Open(Tag.Ul); h.Class("list"u8); h.AttrT(Attr.AriaLabel, "mail.files");
        foreach (var f in files)
        {
            var (kind, icon) = KindOf(f.ContentType);
            new ListRow(new Lead(icon), new Text(Shown.Of(f.Name)), new Meta(kind, f.Size), new Icon(Ic.Download)) { Href = start + Uri.EscapeDataString(f.PartId) }.Write(ref h);
        }
        h.Close(Tag.Ul);
    }

    private static (string Key, string Icon) KindOf(string type) => type switch
    {
        "application/pdf" => ("mail.file.pdf", Ic.Draft),
        _ when type.StartsWith("image/", StringComparison.Ordinal) => ("mail.file.image", Ic.Image),
        _ when type.StartsWith("audio/", StringComparison.Ordinal) => ("mail.file.audio", Ic.Music),
        _ when type.StartsWith("video/", StringComparison.Ordinal) => ("mail.file.video", Ic.Video),
        _ when type.Contains("zip", StringComparison.Ordinal) => ("mail.file.archive", Ic.Archive),
        "text/calendar" => ("mail.file.calendar", Ic.Calendar),
        "message/rfc822" => ("mail.file.mail", Ic.Inbox),
        _ => ("mail.file.other", Ic.Paperclip),
    };

    private sealed class Meta(string kind, long size) : IComponent
    {
        public void Write(ref Html h) { h.T(kind); h.Text(" · "); h.Bytes(size); }
    }
}
