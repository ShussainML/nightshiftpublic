using NightShift.Api.Demo;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NightShift.Api.Auth;
using NightShift.Api.Shops;
using NightShift.Application.Agents;
using NightShift.Application.Audit;
using NightShift.Application.Jobs;
using NightShift.Application.Shops;
using NightShift.Domain.Agents;
using NightShift.Domain.Audit;
using NightShift.Domain.Documents;
using NightShift.Domain.Shops;
using NightShift.Infrastructure.Agents;
using NightShift.Infrastructure.Documents;
using NightShift.Infrastructure.Persistence;

namespace NightShift.Api.Agents;

public sealed record AgentStatus(bool Available, bool Enabled, decimal SpentThisMonthUsd, decimal MonthlyBudgetUsd, int RunsThisMonth);

public sealed record AgentSettings(bool Enabled);

public sealed record AgentRunResponse(AgentOutcome Outcome, IReadOnlyList<string> Notes, string Model, decimal CostUsd, Guid? BillId, DateTimeOffset At);

public sealed record DocumentAgent(bool CanRead, bool Reading, AgentRunResponse? LastRun);

[ApiController]
[Authorize]
[Route("api/shops/{shopId:guid}")]
[ShopAccess(ShopRole.Viewer)]
public sealed class AgentsController(
    NightShiftDbContext db,
    ICurrentShop current,
    IInvoiceModel model,
    IJobQueue jobs,
    IAuditLog audit,
    DocumentService documents,
    Infrastructure.Platform.PlatformService platform,
    IOptions<AgentOptions> options,
    TimeProvider clock) : ControllerBase
{
    private async Task<bool> AvailableAsync(CancellationToken ct) =>
        BooksAgent.Available(model, options.Value) && !(await platform.SwitchesAsync(ct)).AgentsPaused;

    [HttpGet("agents")]
    public async Task<AgentStatus> Status(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var month = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var runs = db.AgentRuns.Where(r => r.At >= month && r.Agent == "books");
        var enabled = await db.Shops.Where(s => s.Id == current.RequiredShopId).Select(s => s.AgentsEnabled).SingleAsync(ct);
        return new AgentStatus(await AvailableAsync(ct), enabled, await runs.SumAsync(r => r.CostUsd, ct),
            options.Value.ShopMonthlyBudgetUsd, await runs.CountAsync(ct));
    }

    /// <summary>The owner's switch. Off until they turn it on, because it sends documents to the model's provider.</summary>
[NotInDemo]
        [HttpPut("agents")]
    [ShopAccess(ShopRole.Owner)]
    public async Task<ActionResult<AgentStatus>> Update(AgentSettings settings, CancellationToken ct)
    {
        if (settings.Enabled && !await AvailableAsync(ct)) return Problem("The agent is not set up on this server.", statusCode: 409);
        var shop = await db.Shops.SingleAsync(s => s.Id == current.RequiredShopId, ct);
        if (shop.AgentsEnabled != settings.Enabled)
        {
            shop.SetAgents(settings.Enabled);
            audit.Record(shop.Id, ActorType.Person, User.UserId().ToString(),
                settings.Enabled ? "agents.enabled" : "agents.disabled", "Shop", shop.Id.ToString());
            await db.SaveChangesAsync(ct);
            if (settings.Enabled) await documents.ReadWaitingAsync(ct);
        }
        return await Status(ct);
    }

    [HttpGet("documents/{documentId:guid}/agent")]
    public async Task<ActionResult<DocumentAgent>> ForDocument(Guid documentId, CancellationToken ct)
    {
        var doc = await db.Documents.AsNoTracking().SingleOrDefaultAsync(d => d.Id == documentId, ct);
        if (doc is null) return NotFound();
        var enabled = await db.Shops.Where(s => s.Id == current.RequiredShopId).Select(s => s.AgentsEnabled).SingleAsync(ct);
        var run = await db.AgentRuns.AsNoTracking().Where(r => r.DocumentId == documentId)
            .OrderByDescending(r => r.At).FirstOrDefaultAsync(ct);
        var reading = doc.Status == DocumentStatus.Processing
                      || await jobs.IsOpenAsync(current.RequiredShopId, BooksAgent.JobFor(documentId), ct);
        var canRead = enabled && await AvailableAsync(ct) && !reading && doc.Status is DocumentStatus.Received or DocumentStatus.Failed;
        return new DocumentAgent(canRead, reading, run is null
            ? null
            : new AgentRunResponse(run.Outcome, run.Notes.Split('\n', StringSplitOptions.RemoveEmptyEntries),
                run.Model, run.CostUsd, run.BillId, run.At));
    }

    [HttpPost("documents/{documentId:guid}/agent")]
    [ShopAccess(ShopRole.Approver)]
    public async Task<IActionResult> Read(Guid documentId, CancellationToken ct)
    {
        var result = await documents.ReadWithAgentAsync(documentId, ct);
        return result.Ok ? Accepted() : this.Refused(result);
    }
}
