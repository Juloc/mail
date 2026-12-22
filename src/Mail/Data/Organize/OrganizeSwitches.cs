namespace Mail.Organize;

/// <summary>
/// The one switch for deleting mail for good (F2). It is off until the owner says whether the first live version has it; then <see cref="DeleteForeverOn"/> becomes true. Off: no list action, no action on the reading page,
/// no tool <c>delete_forever</c>, and the service and the posts refuse. A test runs the app with a switch of its own.
/// </summary>
public sealed record OrganizeSwitches(bool DeleteForever = OrganizeSwitches.DeleteForeverOn)
{
    public const bool DeleteForeverOn = false;
}
