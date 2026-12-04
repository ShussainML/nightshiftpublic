using NightShift.Api.Demo;
using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NightShift.Api.Auth;
using NightShift.Api.Shops;
using NightShift.Application.Agents;
using NightShift.Application.Assistant;
using NightShift.Application.Jobs;
using NightShift.Application.Audit;
using NightShift.Application.Shops;
using NightShift.Domain.Audit;
using NightShift.Domain.Shops;
using NightShift.Infrastructure.Agents;
using NightShift.Infrastructure.Assistant;
using NightShift.Infrastructure.Persistence;

namespace NightShift.Api.Assistant;

public sealed record AssistantStatus(
    bool Available, bool Enabled, decimal SpentThisMonthUsd, decimal MonthlyBudgetUsd, int QuestionsThisMonth);

public sealed record AssistantSettings(bool Enabled);

/// <summary>The link to pass on, after confirming an invitation.</summary>
public sealed record ActionDone(string? Link);

public sealed record SpeechRequest([Required, MaxLength(2000)] string Text);

/// <summary>Empty when nobody was heard speaking.</summary>
public sealed record Heard(string Text);

public sealed record PastMessage(bool FromUser, [Required, MaxLength(4000)] string Text);

/// <summary>The browser keeps the conversation and sends what was said so far; nothing of it is stored here.</summary>
public sealed record AskRequest(
    [Required, MaxLength(1000)] string Message,
    [MaxLength(12)] IReadOnlyList<PastMessage>? History = null,
    [MaxLength(100)] string? Screen = null,
    [MaxLength(5)] string? Language = null);

[ApiController]
[Authorize]
[Route("api/shops/{shopId:guid}/assistant")]
[ShopAccess(ShopRole.Viewer)]
public sealed partial class AssistantController(
    NightShiftDbContext db,
    ICurrentShop current,
    AssistantService assistant,
    VoiceService voice,
    AssistantActions actions,
    AiSpend spend,
    IAuditLog audit,
    IOptions<AssistantOptions> options,
    InvitationMail mail) : ControllerBase
{
    [HttpGet]
    public async Task<AssistantStatus> Status(CancellationToken ct)
    {
        var month = spend.MonthStart;
        var runs = db.AgentRuns.Where(r => r.At >= month && r.Agent == AssistantService.Agent);
        var enabled = await db.Shops.Where(s => s.Id == current.RequiredShopId).Select(s => s.AssistantEnabled).SingleAsync(ct);
        return new AssistantStatus(await assistant.AvailableAsync(ct), enabled, await runs.SumAsync(r => r.CostUsd, ct),
            options.Value.ShopMonthlyBudgetUsd, await runs.CountAsync(r => r.PromptVersion == AssistantService.PromptVersion, ct));
    }

    /// <summary>The owner's switch. Off until they turn it on, because it sends company data to the model's provider.</summary>
[NotInDemo]
        [HttpPut]
    [ShopAccess(ShopRole.Owner)]
    public async Task<ActionResult<AssistantStatus>> Update(AssistantSettings settings, CancellationToken ct)
    {
        if (settings.Enabled && !await assistant.AvailableAsync(ct)) return Problem("The assistant is not set up on this server.", statusCode: 409);
        var shop = await db.Shops.SingleAsync(s => s.Id == current.RequiredShopId, ct);
        if (shop.AssistantEnabled != settings.Enabled)
        {
            shop.SetAssistant(settings.Enabled);
            audit.Record(shop.Id, ActorType.Person, User.UserId().ToString(),
                settings.Enabled ? "assistant.enabled" : "assistant.disabled", "Shop", shop.Id.ToString());
            await db.SaveChangesAsync(ct);
        }
        return await Status(ct);
    }

    [HttpPost("messages")]
    [EnableRateLimiting(RateLimits.Assistant)]
    public async Task<ActionResult<Reply>> Ask(AskRequest request, CancellationToken ct)
    {
        var history = (request.History ?? [])
            .SkipWhile(m => !m.FromUser) // a conversation starts with the person
            .Select(m => new ChatMessage(m.FromUser, m.Text))
            .ToList();
        // Only the shape of our own routes: this goes into the model's instructions.
        var screen = request.Screen is { } s && ScreenShape().IsMatch(s) ? s : null;

        var result = await assistant.AskAsync(current.RequiredShopId, User.UserId(), current.Role!.Value,
            new Question(request.Message.Trim(), history, screen, request.Language == "de" ? "de" : "en"), ct);

        return result.Problem is { } problem ? Refused(problem) : result.Reply!;
    }

    /// <summary>The button on a card. This, never the conversation, is what carries a change out.</summary>
    [HttpPost("actions/{actionId:guid}/confirm")]
    public async Task<ActionResult<ActionDone>> Confirm(Guid actionId, CancellationToken ct)
    {
        // The pause switches stop prepared changes too.
        var enabled = await db.Shops.Where(s => s.Id == current.RequiredShopId).Select(s => s.AssistantEnabled).SingleAsync(ct);
        if (!enabled || !await assistant.AvailableAsync(ct)) return Refused(AskProblem.Off);

        var result = await actions.ConfirmAsync(actionId, User.UserId(), current.Role!.Value, ct);
        if (!result.Ok) return this.Refused(result);
        var token = result.Value!.Link;
        if (token is null) return new ActionDone(null);
        // The new invitation is the latest one made by this person here.
        var userId = User.UserId();
        var invite = await db.Invites.Where(i => i.InvitedBy == userId).OrderByDescending(i => i.CreatedAt)
            .Select(i => new { i.Email, i.Role }).FirstAsync(ct);
        await mail.SendAsync(invite.Email, invite.Role, token, userId, ct);
        return new ActionDone(mail.Link(token));
    }

    [HttpPost("actions/{actionId:guid}/cancel")]
    public async Task<IActionResult> Cancel(Guid actionId, CancellationToken ct) =>
        await actions.CancelAsync(actionId, User.UserId(), ct) ? NoContent() : NotFound();

    /// <summary>A recorded question, as the words in it. The recording is not kept.</summary>
    [HttpPost("transcriptions")]
    [EnableRateLimiting(RateLimits.Assistant)]
    [RequestSizeLimit(VoiceClip.MaxBytes)]
    public async Task<ActionResult<Heard>> Listen(CancellationToken ct)
    {
        using var body = new MemoryStream();
        await Request.Body.CopyToAsync(body, ct);
        var wav = body.ToArray();
        if (!VoiceClip.IsValid(wav))
        {
            ModelState.AddModelError("audio", "That recording could not be read. Record at most 30 seconds.");
            return ValidationProblem(ModelState);
        }
        try
        {
            var (words, problem) = await voice.ListenAsync(current.RequiredShopId, User.UserId(), wav, ct);
            return problem is { } refused ? Refused(refused) : new Heard(words);
        }
        catch (Exception ex) when (ex is ModelUnavailableException or PermanentJobException)
        {
            return Refused(AskProblem.Unavailable);
        }
    }

    /// <summary>An answer spoken: 16-bit mono PCM at 24 kHz, sent as it is made so it can start playing at once.</summary>
    [HttpPost("speech")]
    [EnableRateLimiting(RateLimits.Assistant)]
    public async Task<IActionResult> Speak(SpeechRequest request, CancellationToken ct)
    {
        if (await voice.RefusalAsync(current.RequiredShopId, ct) is { } refused) return Refused(refused);

        await using var chunks = voice.SpeakAsync(current.RequiredShopId, User.UserId(), request.Text, ct)
            .GetAsyncEnumerator(ct);
        try
        {
            // The first piece before anything is sent, so a failure can still be answered as one.
            if (!await chunks.MoveNextAsync()) return Refused(AskProblem.Unavailable);
        }
        catch (Exception ex) when (ex is ModelUnavailableException or PermanentJobException)
        {
            return Refused(AskProblem.Unavailable);
        }

        Response.ContentType = "audio/L16;rate=24000;channels=1";
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Accel-Buffering"] = "no"; // our proxy must pass pieces on as they come
        try
        {
            do
            {
                await Response.Body.WriteAsync(chunks.Current, ct);
                await Response.Body.FlushAsync(ct);
            }
            while (await chunks.MoveNextAsync());
        }
        catch (ModelUnavailableException)
        {
            HttpContext.Abort(); // cut off, not passed off as the whole answer
        }
        return new EmptyResult();
    }

    private ObjectResult Refused(AskProblem problem) => problem switch
    {
        AskProblem.Off => Problem("The assistant is switched off.", statusCode: 409),
        AskProblem.BudgetUsedUp => Problem("The assistant's monthly budget is used up.", statusCode: 409),
        _ => Problem("The assistant could not answer. Try again in a moment.", statusCode: 503),
    };

    [GeneratedRegex(@"^[a-z]+(/(new|[0-9a-fA-F-]{36}))?$")]
    private static partial Regex ScreenShape();
}
