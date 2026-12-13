using System.Globalization;
using Base.Core;

namespace Mail.Items;

/// <summary>What the forms of an entry check, once, for the create and the update: the title is required and at most 200 long, the note is optional and at most 4000 long, the day it is due is empty or a date.</summary>
internal static class ItemInput
{
    /// <summary>
    /// <paramref name="due"/> is the date as <c>yyyy-MM-dd</c> (what a date field posts). Null means "not given" (an AI that changes the title leaves the day alone), the empty text means "no day". <c>Set</c> tells which of the two it was, so an update
    /// knows whether to write it.
    /// </summary>
    public static (string Title, string Note, DateOnly? Due, bool DueSet, Validator Check) Clean(string title, string note, string? due = null)
    {
        var v = new Validator();
        var t = v.Text("title", title, 200);
        var n = v.OptionalText("note", note, 4000, multiline: true);
        DateOnly? day = null;
        if (!string.IsNullOrWhiteSpace(due))
        {
            if (DateOnly.TryParseExact(due.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) day = parsed;
            else v.Fail("due", Validator.NotValid);
        }
        return (t, n, day, due is not null, v);
    }
}
