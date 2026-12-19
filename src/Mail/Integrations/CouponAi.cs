using Base.Core;
using Base.Web;

namespace Mail.Coupons;

/// <summary>
/// The one door of the coupon worker to the AI, shaped like <see cref="Mail.Tidy.ITidyAi"/>: a call for a person with a system text and a text, and the answer text or a fixed error code (<see cref="AiCodes"/>).
/// The real one goes through the base's <see cref="HubAi"/> (AI-01); a test puts its own in, so no hub is needed.
/// </summary>
public interface ICouponAi
{
    Task<Result<string>> AskAsync(Guid userId, string system, string text, int maxTokens, CancellationToken ct);
}

/// <summary>The real <see cref="ICouponAi"/>: purpose <c>mail.coupons</c> of the base's hub client (it counts the call against the person's limit and logs only the purpose and the code).</summary>
public sealed class HubCouponAi(HubAi hub) : ICouponAi
{
    public const string Purpose = "mail.coupons";

    public Task<Result<string>> AskAsync(Guid userId, string system, string text, int maxTokens, CancellationToken ct) =>
        hub.AskAsync(userId, Purpose, system, text, ct, maxTokens);
}
