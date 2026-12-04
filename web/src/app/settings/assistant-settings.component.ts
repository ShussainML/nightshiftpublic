import { ChangeDetectionStrategy, Component, OnInit, inject, signal } from '@angular/core';
import { errorMessage } from '../core/api.models';
import { AssistantService } from '../core/assistant.service';
import { TPipe, locale, t } from '../core/i18n';
import { ShopService } from '../core/shop.service';
import { DialogService } from '../ui/dialog.service';
import { ToastService } from '../ui/toast.service';

/** The owner's switch for the assistant, with what it has used this month. */
@Component({
  selector: 'ns-assistant-settings',
  imports: [TPipe],
  changeDetection: ChangeDetectionStrategy.OnPush,
  styles: `:host { display: contents; } .stack { align-items: flex-start; }`,
  template: `
    <div class="section">
      <div class="section__intro">
        <h2>{{ 'Assistant' | t }}</h2>
        <p>{{ 'Answers your team’s questions, and prepares changes that happen only when a person presses Confirm.' | t }}</p>
      </div>
      @if (status(); as s) {
        <div class="card">
          <div class="card__body stack">
            <span class="badge" [class.badge--success]="s.enabled">{{ (s.enabled ? 'On' : 'Off') | t }}</span>
            @if (!s.available) {
              <p class="muted small">{{ 'The assistant is not set up on this server.' | t }}</p>
            } @else {
              <p class="muted small">{{ 'Questions, recordings of spoken ones, and the company data needed to answer them (such as supplier names, amounts, document names, email subjects and your team’s names), are sent to Google Gemini.' | t }}</p>
              <p class="muted small">
                {{ 'This month: {n} questions, {spent} of {limit}.' | t: { n: s.questionsThisMonth, spent: usd(s.spentThisMonthUsd), limit: usd(s.monthlyBudgetUsd) } }}
              </p>
            }
          </div>
          <div class="card__footer">
            @if (s.enabled) {
              <button type="button" class="btn btn--danger-quiet" [class.is-loading]="busy()" (click)="set(false)">{{ 'Turn off' | t }}</button>
            } @else {
              <button type="button" class="btn btn--primary" [class.is-loading]="busy()" [disabled]="!s.available" (click)="turnOn()">
                {{ 'Turn on' | t }}
              </button>
            }
          </div>
        </div>
      } @else {
        <div class="skeleton" style="height: 120px"></div>
      }
    </div>
  `,
})
export class AssistantSettingsComponent implements OnInit {
  private readonly assistant = inject(AssistantService);
  private readonly shops = inject(ShopService);
  private readonly dialogs = inject(DialogService);
  private readonly toasts = inject(ToastService);

  protected readonly status = this.assistant.status;
  protected readonly busy = signal(false);

  ngOnInit(): void {
    void this.assistant.refresh(this.shops.shop()!.id);
  }

  protected usd(value: number): string {
    return new Intl.NumberFormat(locale, { style: 'currency', currency: 'USD' }).format(value);
  }

  protected async turnOn(): Promise<void> {
    const ok = await this.dialogs.confirm({
      title: t('Turn on the assistant?'),
      message: t('Questions, recordings of spoken ones, and the company data needed to answer them will be sent to Google Gemini. Google does not use them to train its models.'),
      confirmText: t('Turn on'),
    });
    if (ok) await this.set(true);
  }

  protected async set(enabled: boolean): Promise<void> {
    if (this.busy()) return;
    this.busy.set(true);
    try {
      await this.assistant.setEnabled(this.shops.shop()!.id, enabled);
    } catch (err) {
      this.toasts.error(errorMessage(err));
    } finally {
      this.busy.set(false);
    }
  }
}
