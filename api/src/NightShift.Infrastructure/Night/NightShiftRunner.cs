using NightShift.Application.Shops;
using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightShift.Application.Email;
using NightShift.Application.Jobs;
using NightShift.Domain.Accounting;
using NightShift.Domain.Bills;
using NightShift.Domain.Documents;
using NightShift.Domain.Shops;
using NightShift.Infrastructure.Accounting;
using NightShift.Infrastructure.Agents;
using NightShift.Infrastructure.Persistence;

namespace NightShift.Infrastructure.Night;

/// <summary>
/// What happens on each company's own clock: in the night the books are refreshed and waiting documents
/// read; in the morning one email lists what needs a person. Each happens once per local day, claimed in
/// the database, so two servers or a restart do not repeat it.
/// </summary>
public sealed class NightShiftRunner(
    NightShiftDbContext db,
    IJobQueue jobs,
    IEmailSender email,
    IEmailOutbox outbox,
    IConfiguration config,
    IServiceScopeFactory scopes,
    IOptions<Demo.DemoOptions> demo,
    ILogger<NightShiftRunner> log)
{
    // Local hours. The windows end, so a server that was down does not send "good morning" at night.
    private const int NightFrom = 1, NightUntil = 6, MorningFrom = 6, MorningUntil = 11;
    private const int MostDocuments = 50, MostListed = 10;

    /// <param name="only">Limits the run to one company; for tests.</param>
    public async Task TickAsync(DateTimeOffset now, Guid? only = null, CancellationToken ct = default)
    {
        // Finished work is kept a month for looking into, then cleared.
        var old = now.ToUniversalTime().AddDays(-30);
        await db.Jobs
            .Where(j => (j.Status == Domain.Jobs.JobStatus.Done || j.Status == Domain.Jobs.JobStatus.Failed) && j.FinishedAt < old)
            .ExecuteDeleteAsync(ct);
        var stale = now.ToUniversalTime().AddDays(-1);
        await db.AssistantActions.IgnoreQueryFilters().Where(a => a.ExpiresAt < stale).ExecuteDeleteAsync(ct);
        await EraseExpiredDemosAsync(now, only, ct);
        await ForgetOldVisitsAsync(now, ct);

        // Demo companies have no night run and get no email.
        var shops = await db.Shops.AsNoTracking().Where(s => s.DemoExpiresAt == null && (only == null || s.Id == only))
            .Select(s => new { s.Id, s.TimeZone }).ToListAsync(ct);
        foreach (var shop in shops)
        {
            if (!TimeZoneInfo.TryFindSystemTimeZoneById(shop.TimeZone, out var zone)) continue;
            var local = TimeZoneInfo.ConvertTime(now, zone);
            var today = DateOnly.FromDateTime(local.DateTime);
            try
            {
                if (local.Hour is >= NightFrom and < NightUntil && await ClaimNight(shop.Id, today, ct))
                    await Night(shop.Id, ct);
                if (local.Hour is >= MorningFrom and < MorningUntil && email.IsConfigured && await ClaimMorning(shop.Id, today, ct))
                    await Morning(shop.Id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One company's trouble does not stop the others.
                log.LogError(ex, "The night run failed for shop {ShopId}", shop.Id);
            }
        }
    }

    /// <summary>What was recorded about demo visitors goes when its time is up, the address first.</summary>
    private async Task ForgetOldVisitsAsync(DateTimeOffset now, CancellationToken ct)
    {
        var addresses = now.ToUniversalTime().AddDays(-demo.Value.KeepIpDays);
        await db.DemoVisits.Where(v => v.Ip != null && v.StartedAt < addresses)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.Ip, (string?)null), ct);
        var visits = now.ToUniversalTime().AddDays(-demo.Value.KeepVisitDays);
        await db.DemoVisits.Where(v => v.StartedAt < visits).ExecuteDeleteAsync(ct);
        // People who signed up go a year after their last demo; an address never proved goes after a week.
        var unproved = now.ToUniversalTime().AddDays(-7);
        await db.DemoSignups
            .Where(s => s.LastStartedAt < visits || (s.LastStartedAt == null && s.CreatedAt < unproved))
            .ExecuteDeleteAsync(ct);
    }

    private async Task EraseExpiredDemosAsync(DateTimeOffset now, Guid? only, CancellationToken ct)
    {
        var utc = now.ToUniversalTime();
        var expired = await db.Shops.AsNoTracking()
            .Where(s => s.DemoExpiresAt != null && s.DemoExpiresAt <= utc && (only == null || s.Id == only))
            .Select(s => s.Id).Take(20).ToListAsync(ct);
        foreach (var shopId in expired)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                scope.ServiceProvider.GetRequiredService<ICurrentShop>().Set(shopId, role: null);
                var owner = await db.ShopMembers.IgnoreQueryFilters()
                    .Where(m => m.ShopId == shopId && m.Role == ShopRole.Owner).Select(m => m.UserId).FirstOrDefaultAsync(ct);
                await scope.ServiceProvider.GetRequiredService<Shops.CompanyEraser>().EraseAsync(owner, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "An expired demo company {ShopId} could not be erased", shopId);
            }
        }
    }

    private async Task<bool> ClaimNight(Guid shopId, DateOnly today, CancellationToken ct) =>
        await db.Shops.Where(s => s.Id == shopId && (s.LastNightRun == null || s.LastNightRun < today))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastNightRun, today), ct) == 1;

    private async Task<bool> ClaimMorning(Guid shopId, DateOnly today, CancellationToken ct) =>
        await db.Shops.Where(s => s.Id == shopId && s.MorningEmail && (s.LastMorningEmail == null || s.LastMorningEmail < today))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastMorningEmail, today), ct) == 1;

    private async Task Night(Guid shopId, CancellationToken ct)
    {
        // Books first, so the documents are read against today's suppliers and accounts.
        if (await db.AccountingConnections.IgnoreQueryFilters()
                .AnyAsync(c => c.ShopId == shopId && c.Status == ConnectionStatus.Connected, ct))
            await jobs.EnqueueAsync(shopId, AccountingService.SyncJob, ct);

        if (!await db.Shops.AnyAsync(s => s.Id == shopId && s.AgentsEnabled, ct)) return;
        var waiting = await db.Documents.IgnoreQueryFilters()
            .Where(d => d.ShopId == shopId && d.Status == DocumentStatus.Received)
            .OrderBy(d => d.ReceivedAt).Take(MostDocuments).Select(d => d.Id).ToListAsync(ct);
        foreach (var id in waiting) await jobs.EnqueueAsync(shopId, BooksAgent.JobFor(id), ct);
    }

    private async Task Morning(Guid shopId, CancellationToken ct)
    {
        var shop = await db.Shops.AsNoTracking().SingleAsync(s => s.Id == shopId, ct);
        var bills = await db.BillProposals.IgnoreQueryFilters().AsNoTracking()
            .Where(b => b.ShopId == shopId && (b.Status == BillStatus.Pending || b.Status == BillStatus.Failed))
            .OrderBy(b => b.CreatedAt).ToListAsync(ct);
        var documents = await db.Documents.IgnoreQueryFilters().AsNoTracking()
            .Where(d => d.ShopId == shopId && d.Status == DocumentStatus.Failed)
            .OrderBy(d => d.ReceivedAt).Select(d => d.FileName).ToListAsync(ct);
        var unsent = await db.BillProposals.IgnoreQueryFilters().AsNoTracking()
            .Where(b => b.ShopId == shopId && b.Status == BillStatus.Approved && b.Note != null)
            .OrderBy(b => b.CreatedAt).ToListAsync(ct);
        if (bills.Count == 0 && documents.Count == 0 && unsent.Count == 0) return; // nothing waits: no email

        var recipients = await (
            from m in db.ShopMembers.IgnoreQueryFilters()
            join u in db.Users on m.UserId equals u.Id
            where m.ShopId == shopId && m.Role != ShopRole.Viewer
            select u.Email!).ToListAsync(ct);

        var german = shop.Language == "de";
        var culture = CultureInfo.GetCultureInfo(german ? "de-DE" : "en-US");
        var text = new StringBuilder();
        void Section<T>(string heading, IReadOnlyList<T> rows, Func<T, string> line)
        {
            if (rows.Count == 0) return;
            text.Append(heading).Append(" (").Append(rows.Count).Append(")\n");
            foreach (var row in rows.Take(MostListed)) text.Append("- ").Append(line(row)).Append('\n');
            if (rows.Count > MostListed) text.Append(german ? "- … und weitere\n" : "- … and more\n");
            text.Append('\n');
        }
        text.Append(german ? $"Guten Morgen. Das wartet bei {shop.Name}:\n\n" : $"Good morning. This is waiting at {shop.Name}:\n\n");
        Section(german ? "Rechnungen zur Freigabe" : "Bills to approve", bills,
            b => $"{b.Draft.VendorName} {b.Draft.Number}: {b.Draft.Total.ToString("N2", culture)}");
        Section(german ? "Freigegeben, aber noch nicht in den Büchern" : "Approved but not yet in the books", unsent,
            b => $"{b.Draft.VendorName} {b.Draft.Number}: {b.Draft.Total.ToString("N2", culture)}");
        Section(german ? "Dokumente, die jemand ansehen muss" : "Documents that need a person", documents, name => name);
        var link = $"{(config["App:PublicUrl"] ?? "").TrimEnd('/')}/s/{shopId}/queue";
        text.Append(german
            ? $"{link}\n\nDiese E-Mail stellt der Inhaber in den Einstellungen ab."
            : $"{link}\n\nThe owner can turn this email off in Settings.");

        var count = bills.Count + documents.Count + unsent.Count;
        var subject = german
            ? $"{count} Vorgang/Vorgänge warten auf Sie"
            : $"{count} item(s) waiting for you";
        foreach (var to in recipients)
            outbox.Enqueue(new EmailMessage(to, subject, text.ToString(), german ? "Morgenliste öffnen" : "Open the morning queue",
                german ? "de" : "en"));
        log.LogInformation("Morning email for shop {ShopId} queued to {Count} people", shopId, recipients.Count);
    }
}

internal sealed class NightShiftWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<NightShiftWorker> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<NightShiftRunner>()
                        .TickAsync(clock.GetUtcNow(), ct: stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Night run tick failed"); }
            }
        }
        catch (OperationCanceledException) { }
    }
}
