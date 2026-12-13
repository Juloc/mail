using Base.Ui;

namespace Mail.Items;

/// <summary>
/// Deleting the chosen entries of the list together. The list posts its chosen rows (<c>id</c>, one per row) and the pressed action (<c>do=delete</c>) here; the answer is the question first, as a page (DIALOG-01):
/// "N entries are deleted for good", with cancel leading back to the list. Its button posts the same ids again with <c>confirm=1</c>, and then ONE service deletes them in ONE transaction. Another person's id
/// changes nothing and is no error that tells: the question and the answer are the same for it (DATA-03). It takes no get (the question is only the answer to the list's form), and a viewer, who has no
/// <c>items.write</c>, is refused by the guard before anything is read.
/// </summary>
[Page("/items/bulk", "items.write", PostOnly = true, MaxBody = 16 * 1024)]
public sealed class ItemsBulkPage(DeleteItems delete, ReadItemTitles titles) : Page
{
    private List<Guid> _ids = [];
    private string _named = "";

    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        // what is not an id is dropped, and a repeated one counts once
        _ids = [.. form.GetAll("id").Select(x => Guid.TryParse(x, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct()];
        if (_ids.Count == 0 || form.Get(TableSelection<ItemRow>.ActionField) != "delete" && form.Get("confirm") != "1") return PageResult.Redirect("/");
        if (form.Get("confirm") != "1")
        {
            // the question names the entries (decision 485): the first three titles, and how many more
            var read = await c.Run(titles, new ItemIds(_ids));
            if (read.Ok) _named = string.Join(", ", read.Value) + (_ids.Count > read.Value.Length ? " ..." : "");
            return PageResult.Render();
        }
        var result = await c.Run(delete, new ItemIds(_ids));
        return result.Ok ? PageResult.Redirect("/", "hint.deleted_many") : PageResult.From(result.Error!);
    }

    public override void Define(PageBody page) =>
        page.Title("items.bulk_title").AddDialog(new Confirm("items.bulk_delete_title", "items.bulk_delete_text", null, null, "common.delete_for_good", "/items/bulk", "/")
        {
            IconName = Ic.Trash,
            TitleValues = [("n", _ids.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))],
            QuestionValues = [("titles", _named)],
            Fields = [.. _ids.Select(id => ("id", id.ToString())), ("confirm", "1")],
        });
}
