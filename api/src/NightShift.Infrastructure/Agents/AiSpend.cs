using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NightShift.Infrastructure.Persistence;

namespace NightShift.Infrastructure.Agents;

/// <summary>
/// The one ledger of money spent on models (agent_runs), by calendar month in UTC. Each agent has its own
/// limit per company, and one limit covers everything on this server.
/// </summary>
public sealed class AiSpend(NightShiftDbContext db, IOptions<AgentOptions> options, TimeProvider clock)
{
    public DateTimeOffset MonthStart
    {
        get
        {
            var now = clock.GetUtcNow();
            return new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        }
    }

    public async Task<bool> UsedUpAsync(Guid shopId, string agent, decimal shopLimit, CancellationToken ct)
    {
        var month = MonthStart;
        var all = db.AgentRuns.IgnoreQueryFilters().Where(r => r.At >= month);
        return await all.SumAsync(r => r.CostUsd, ct) >= options.Value.MonthlyBudgetUsd
               || await all.Where(r => r.ShopId == shopId && r.Agent == agent).SumAsync(r => r.CostUsd, ct) >= shopLimit;
    }
}
