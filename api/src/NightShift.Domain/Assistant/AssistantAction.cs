using NightShift.Domain.Common;

namespace NightShift.Domain.Assistant;

public enum ActionState
{
    /// <summary>Shown as a card, waiting for the person's button.</summary>
    Pending = 0,

    /// <summary>The button was pressed and it is being carried out. Never carried out twice.</summary>
    Confirmed = 1,

    Done = 2,

    /// <summary>Refused when carried out, usually because something changed since the card was shown.</summary>
    Failed = 3,

    Cancelled = 4,
}

/// <summary>
/// A change the assistant prepared and nobody has made. It holds the exact values the card shows; only the
/// person it was shown to can confirm it, once, while it is fresh.
/// </summary>
public sealed class AssistantAction : IShopOwned
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid ShopId { get; private set; }
    public Guid UserId { get; private set; }
    public string Kind { get; private set; } = "";

    /// <summary>JSON of what will be done, as the card showed it.</summary>
    public string Values { get; private set; } = "{}";

    public ActionState State { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }

    private AssistantAction() { }

    public AssistantAction(Guid shopId, Guid userId, string kind, string values, DateTimeOffset now)
    {
        ShopId = shopId;
        UserId = userId;
        Kind = kind;
        Values = values;
        CreatedAt = now;
        ExpiresAt = now + Lifetime;
    }

    public void Finish(bool done) => State = done ? ActionState.Done : ActionState.Failed;
}
