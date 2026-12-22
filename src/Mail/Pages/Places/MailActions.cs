namespace Mail.Places;

/// <summary>The words a list posts as <c>do</c> to <c>/mail/act</c> (F2): one per action on the chosen rows.</summary>
public static class MailActions
{
    public const string Archive = "archive", Move = "move", MoveTo = "move_to", Read = "read", Unread = "unread", Star = "star", Unstar = "unstar", Trash = "trash",
        Restore = "restore", DeleteForever = "delete_forever", DeleteForeverYes = "delete_forever_yes";
}
