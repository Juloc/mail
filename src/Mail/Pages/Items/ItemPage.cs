using Base.Ui;

namespace Mail.Items;

/// <summary>
/// One entry: its note, its state and when it was made, with a way back to the list. A person who may write sees the edit icon, the question before deleting, and the button that ticks it off or opens it again
/// (a small form that posts). Another person's entry is 404.
/// </summary>
[Page("/items/{id:guid}", "items.read")]
public sealed class ItemPage(ReadItem read, Base.Web.Files.ListFiles files) : Page
{
    private ItemRow _item = new(Guid.Empty, "", "", false, default);
    private bool _canWrite;
    private string _here = "/";
    private IReadOnlyList<AttachmentEntry> _files = [];

    public override async ValueTask Load(PageContext c)
    {
        _canWrite = c.Allows("items.write");
        _here = c.Here;
        var result = await c.Run(read, c.RouteGuid("id") ?? Guid.Empty);
        if (!result.Ok) { c.Fail(result.Error!); return; }
        _item = result.Value;
        // the files of this entry (decision 407): the owner key is the entry's address, so the part of the base needs nothing of this app's tables
        var attached = await c.Run(files, new Base.Web.Files.FileQuery(OwnerKey(_item.Id)));
        if (attached.Ok) _files = Base.Web.Files.FileEntries.Of(attached.Value.Files);
    }

    private static string OwnerKey(Guid id) => "item:" + id;

    private sealed class Facts(ItemRow item) : IComponent
    {
        public void Write(ref Html h)
        {
            h.Open(Tag.Dl); h.Class("facts"u8);
            h.Open(Tag.Dt); h.T("items.col.state"); h.Close(Tag.Dt);
            h.Open(Tag.Dd); Badge.Write(ref h, ItemWords.State(item.Done), ItemWords.BadgeKind(item.Done)); h.Close(Tag.Dd);
            h.Open(Tag.Dt); h.T("items.created"); h.Close(Tag.Dt);
            h.Open(Tag.Dd); h.Stamp(item.CreatedAt); h.Close(Tag.Dd);
            if (item.Due is { } due) { h.Open(Tag.Dt); h.T("items.col.due"); h.Close(Tag.Dt); h.Open(Tag.Dd); h.ShortDate(due); h.Close(Tag.Dd); }
            h.Close(Tag.Dl);
        }
    }

    public override void Define(PageBody page)
    {
        var id = _item.Id;
        page.TitleOf(_item.Title).Back("/").KeepTitle().Layout("narrow stack");     // a deep page keeps its title on a phone (Caddy 7)
        IComponent note = _item.Note.Length > 0 ? new El(Tag.P, new Text(_item.Note)).Class("pre") : new El(Tag.P, new T("items.no_note")).Class("muted");
        page.Add(new Card(null, note, new Facts(_item)));
        page.Add(new Card("items.files", new Attachments(OwnerKey(id), _files, _here) { CanUpload = _canWrite }));
        if (!_canWrite) return;
        var toggle = new Form($"/items/{id}/done", new HiddenField("next", _here), new HiddenField("done", _item.Done ? "0" : "1"),
            new Button(ItemWords.Toggle(_item.Done), _item.Done ? ButtonKind.Outline : ButtonKind.Primary) { IconName = _item.Done ? Ic.Refresh : Ic.Check }) { Layout = "" };
        // the actions in one row (P2): the main one first, Delete set apart at the right
        page.Add(new El(Tag.Div, new LinkButton($"/items/{id}/edit", "common.edit", ButtonKind.Outline) { IconName = Ic.Edit, Dialog = true }, toggle,
            new PostButton($"/items/{id}/trash", "common.delete") { Kind = ButtonKind.QuietDanger, Mini = false, IconName = Ic.Trash, Fields = [("next", "/")] }).Class("cluster").Class("actions-row"));
    }
}
