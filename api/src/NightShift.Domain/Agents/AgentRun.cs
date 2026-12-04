using NightShift.Domain.Common;

namespace NightShift.Domain.Agents;

public enum AgentOutcome
{
    /// <summary>A draft bill waits in the queue.</summary>
    Drafted = 0,

    /// <summary>Read, but something did not check out; a person has to enter it.</summary>
    NeedsPerson = 1,

    NotAnInvoice = 2,

    /// <summary>The model could not be reached or gave nothing usable.</summary>
    Failed = 3,

    /// <summary>The assistant answered a question.</summary>
    Answered = 4,
}

/// <summary>One call to a model and what came of it: the record of what was spent and why.</summary>
public sealed class AgentRun : IShopOwned
{
    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid ShopId { get; private set; }
    /// <summary>The document read; none for a question to the assistant.</summary>
    public Guid? DocumentId { get; private set; }

    /// <summary>Who asked, for a question to the assistant.</summary>
    public Guid? AskedBy { get; private set; }

    public string Agent { get; private set; } = "";
    public string PromptVersion { get; private set; } = "";
    public string Model { get; private set; } = "";
    public int InputTokens { get; private set; }

    /// <summary>Includes the model's thinking, which is billed as output.</summary>
    public int OutputTokens { get; private set; }

    public decimal CostUsd { get; private set; }
    public AgentOutcome Outcome { get; private set; }

    /// <summary>What was checked or what stopped it, or the tools used to answer; one per line.</summary>
    public string Notes { get; private set; } = "";

    public Guid? BillId { get; private set; }
    public DateTimeOffset At { get; private set; }

    private AgentRun() { }

    public AgentRun(Guid shopId, Guid? documentId, string agent, string promptVersion, string model,
        int inputTokens, int outputTokens, decimal costUsd, DateTimeOffset at, Guid? askedBy = null)
    {
        AskedBy = askedBy;
        ShopId = shopId;
        DocumentId = documentId;
        Agent = agent;
        PromptVersion = promptVersion;
        Model = model;
        InputTokens = inputTokens;
        OutputTokens = outputTokens;
        CostUsd = costUsd;
        At = at;
        Outcome = AgentOutcome.Failed;
    }

    public void Finish(AgentOutcome outcome, IEnumerable<string> notes, Guid? billId = null)
    {
        Outcome = outcome;
        var text = string.Join('\n', notes);
        Notes = text.Length <= 2000 ? text : text[..2000];
        BillId = billId;
    }
}
