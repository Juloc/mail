namespace Mail.Data.Mailbox;

/// <summary>
/// Whose mailbox the app may open: an active person whose access holds (AUTH-14: the hub's <c>access_ended</c> marks them <c>hub_ended_at</c>, a block and a delete change their state). Mail's own statements
/// join this wherever something happens without the person being there.
/// </summary>
public static class Access
{
    /// <summary>The condition on a column that names the owner.</summary>
    public static string Holds(string ownerColumn) => $"exists (select 1 from users u where u.id = {ownerColumn} and u.state = 'active' and u.hub_ended_at is null)";
}
