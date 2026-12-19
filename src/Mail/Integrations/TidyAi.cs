using Base.Core;
using Base.Web;

namespace Mail.Tidy;

/// <summary>
/// The one door of the tidy worker to the AI: a call for a person with a system text and a text, and the answer text or a fixed error code (<see cref="AiCodes"/>). The real one goes through the base's <see cref="HubAi"/> (AI-01);
/// a test puts its own in (a made-up answer), so no hub is needed.
/// </summary>
public interface ITidyAi
{
    Task<Result<string>> AskAsync(Guid userId, string system, string text, int maxTokens, CancellationToken ct);
}

/// <summary>The real <see cref="ITidyAi"/>: purpose <c>mail.tidy</c> of the base's hub client (it counts the call against the person's limit and logs only the purpose and the code).</summary>
public sealed class HubTidyAi(HubAi hub) : ITidyAi
{
    public const string Purpose = "mail.tidy";

    public Task<Result<string>> AskAsync(Guid userId, string system, string text, int maxTokens, CancellationToken ct) =>
        hub.AskAsync(userId, Purpose, system, text, ct, maxTokens);
}
