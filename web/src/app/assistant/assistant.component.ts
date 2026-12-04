import {
  ChangeDetectionStrategy, Component, DestroyRef, ElementRef, OnInit, computed, effect, inject, input, signal, viewChild,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { CopyButtonComponent } from '../ui/copy-button.component';
import { cardTitle, rowLabel, rowValue } from './action-card';
import { errorMessage } from '../core/api.models';
import { AssistantService, ChatItem } from '../core/assistant.service';
import { AuthService } from '../core/auth.service';
import { TPipe, t } from '../core/i18n';
import { MAX_SECONDS, Recording, voiceSupported } from '../core/recording';
import { ShopService } from '../core/shop.service';
import { IconComponent } from '../ui/icon.component';
import { Target, target } from './screen-link';

/**
 * The assistant, on every screen of a company: a button, and a panel that is the whole screen on a phone.
 * It answers, and prepares changes shown as cards; only the person's button carries one out. A question can
 * be typed or spoken, and only a spoken one is answered aloud.
 */
@Component({
  selector: 'ns-assistant',
  imports: [TPipe, FormsModule, IconComponent, CopyButtonComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  styleUrl: './assistant.component.scss',
  host: { '(document:keydown.escape)': 'close()' },
  template: `
    @if (status()?.available) {
      @if (!open()) {
        <button type="button" class="fab" [class.fab--pushed]="pushed()" (click)="show()"
                [attr.aria-label]="'Ask the assistant' | t" [title]="'Ask the assistant' | t">
          <ns-icon [name]="canSpeak ? 'mic' : 'chat'" [size]="24" />
        </button>
      } @else {
        <section #panel class="panel" role="dialog" [attr.aria-label]="'Assistant' | t">
          <header class="head">
            <h2>{{ 'Assistant' | t }}</h2>
            @if (items().length) {
              <button type="button" class="btn btn--ghost btn--icon" (click)="clear()" [disabled]="busy()"
                      [attr.aria-label]="'New conversation' | t" [title]="'New conversation' | t">
                <ns-icon name="trash" />
              </button>
            }
            <button type="button" class="btn btn--ghost btn--icon" (click)="close()" [attr.aria-label]="'Close' | t" [title]="'Close' | t">
              <ns-icon name="x" />
            </button>
          </header>

          <div #log class="log" aria-live="polite">
            @if (!status()!.enabled) {
              <div class="intro">
                @if (isOwner()) {
                  <p>{{ 'The assistant is off. Turn it on in Settings.' | t }}</p>
                  <button type="button" class="btn btn--primary" (click)="go({ path: ['settings'], label: '' })">{{ 'Settings' | t }}</button>
                } @else {
                  <p>{{ 'The assistant is off. The owner can turn it on in Settings.' | t }}</p>
                }
              </div>
            } @else if (!items().length) {
              <div class="intro">
                <p>{{ 'Ask how something works, or about your company’s bills and documents.' | t }}</p>
                @for (s of suggestions; track s) {
                  <button type="button" class="btn" (click)="send(s)">{{ s }}</button>
                }
              </div>
            }
            @for (item of items(); track $index) {
              <div class="msg" [class.msg--me]="item.fromUser">
                <div class="bubble">{{ item.text }}</div>
                @for (a of item.actions ?? []; track a.id) {
                  <div class="act" role="group" [attr.aria-label]="title(a.kind)">
                    <strong>{{ title(a.kind) }}</strong>
                    <dl>
                      @for (row of a.rows; track $index) {
                        <div [class.act__warn]="row.label === 'Warning'"><dt>{{ label(row) }}</dt><dd>{{ value(row) }}</dd></div>
                      }
                    </dl>
                    @switch (a.state) {
                      @case ('done') {
                        <p class="act__done" role="status"><ns-icon name="check-circle" [size]="18" /> {{ 'Done' | t }}</p>
                        @if (a.link) {
                          <p class="muted small">{{ 'Send them this link. It works once, for 7 days.' | t }}</p>
                          <div class="copy-field"><code>{{ a.link }}</code><ns-copy-button [text]="a.link" /></div>
                        }
                      }
                      @case ('cancelled') { <p class="muted small" role="status">{{ 'Cancelled. Nothing was changed.' | t }}</p> }
                      @case ('failed') { <p class="alert alert--warning" role="alert"><ns-icon name="alert" /><span>{{ a.message }}</span></p> }
                      @default {
                        <div class="act__buttons">
                          <button type="button" class="btn" [disabled]="a.state === 'working'" (click)="cancelCard(a.id)">{{ 'Cancel' | t }}</button>
                          <button type="button" class="btn btn--primary" [class.is-loading]="a.state === 'working'" (click)="confirm(a.id)">
                            {{ 'Confirm' | t }}
                          </button>
                        </div>
                      }
                    }
                  </div>
                }
                @if (targets(item).length) {
                  <div class="links">
                    @for (to of targets(item); track $index) {
                      <button type="button" class="btn btn--sm" (click)="go(to)">{{ to.label }} <ns-icon name="arrow-right" /></button>
                    }
                  </div>
                }
              </div>
            }
            @if (busy()) { <div class="msg thinking" role="status"><div class="bubble">{{ 'Looking…' | t }}</div></div> }
          </div>

          @if (status()!.enabled) {
            <div class="foot">
              @if (error(); as message) {
                <div class="alert alert--warning" role="alert"><ns-icon name="alert" /><span>{{ message }}</span></div>
              }
              @if (speaking()) {
                <button type="button" class="btn btn--sm quiet" (click)="stopSpeaking()">
                  <ns-icon name="stop" /> {{ 'Stop speaking' | t }}
                </button>
              }
              @switch (voice()) {
                @case ('listening') {
                  <div class="compose">
                    <button type="button" class="btn btn--ghost" (click)="cancelRecording()" [attr.aria-label]="'Cancel' | t" [title]="'Cancel' | t">
                      <ns-icon name="x" />
                    </button>
                    <div class="listening" role="status">
                      <span class="listening__dot"></span> {{ 'Listening… {seconds}s' | t: { seconds: seconds() } }}
                    </div>
                    <button type="button" class="btn btn--primary" (click)="finishRecording()" [attr.aria-label]="'Send' | t" [title]="'Send' | t">
                      <ns-icon name="send" />
                    </button>
                  </div>
                }
                @case ('writing') {
                  <div class="compose"><div class="listening" role="status">{{ 'Writing down what you said…' | t }}</div></div>
                }
                @default {
                  <form class="compose" (ngSubmit)="send(draft())">
                    <textarea #box name="question" rows="1" maxlength="1000" enterkeyhint="send"
                              [ngModel]="draft()" (ngModelChange)="draft.set($event)" (keydown.enter)="onEnter($event)"
                              [attr.aria-label]="'Your question' | t" [placeholder]="'Your question' | t"></textarea>
                    @if (canSpeak && !draft().trim()) {
                      <button type="button" class="btn btn--primary" [disabled]="busy()" (click)="record()"
                              [attr.aria-label]="'Speak your question' | t" [title]="'Speak your question' | t">
                        <ns-icon name="mic" />
                      </button>
                    } @else {
                      <button class="btn btn--primary" [disabled]="busy() || !draft().trim()" [attr.aria-label]="'Send' | t" [title]="'Send' | t">
                        <ns-icon name="send" />
                      </button>
                    }
                  </form>
                }
              }
              <p class="muted small note">{{ 'It can be wrong. Nothing changes until you press Confirm.' | t }}</p>
            </div>
          }
        </section>
      }
    }
  `,
})
export class AssistantComponent implements OnInit {
  private readonly assistant = inject(AssistantService);
  private readonly auth = inject(AuthService);
  private readonly shops = inject(ShopService);
  private readonly router = inject(Router);

  /** On a screen without the bottom tab bar, the button sits lower. */
  readonly pushed = input(false);

  protected readonly status = this.assistant.status;
  protected readonly items = this.assistant.items;
  protected readonly busy = this.assistant.busy;
  protected readonly error = this.assistant.error;
  protected readonly isOwner = computed(() => this.shops.isOwner());
  protected readonly open = signal(false);
  protected readonly speaking = this.assistant.speaking;
  protected readonly draft = signal('');
  protected readonly canSpeak = voiceSupported();
  protected readonly voice = signal<'idle' | 'starting' | 'listening' | 'writing'>('idle');
  protected readonly seconds = signal(0);
  private recording?: Recording;
  private timer?: ReturnType<typeof setInterval>;
  protected readonly suggestions = [
    t('What is waiting for me?'),
    t('How do I get invoices in?'),
    t('What should I do next?'),
  ];

  private readonly log = viewChild<ElementRef<HTMLElement>>('log');
  private readonly panel = viewChild<ElementRef<HTMLElement>>('panel');
  private readonly box = viewChild<ElementRef<HTMLTextAreaElement>>('box');
  private readonly phone = window.matchMedia('(max-width: 639px)');

  constructor() {
    // Keep the newest message in view.
    effect(() => {
      this.items();
      this.busy();
      const log = this.log()?.nativeElement;
      if (log) requestAnimationFrame(() => (log.scrollTop = log.scrollHeight));
    });

    // A phone's keyboard covers the page without resizing it, so the panel follows the visible part.
    const view = window.visualViewport;
    const fit = () => {
      const panel = this.panel()?.nativeElement;
      if (!panel || !view) return;
      const onPhone = this.phone.matches;
      panel.style.height = onPhone ? `${view.height}px` : '';
      panel.style.top = onPhone ? `${view.offsetTop}px` : '';
      panel.style.bottom = onPhone ? 'auto' : '';
    };
    effect(() => {
      if (this.panel()) fit();
    });
    view?.addEventListener('resize', fit);
    view?.addEventListener('scroll', fit);
    inject(DestroyRef).onDestroy(() => {
      this.cancelRecording();
      this.assistant.stopSpeaking();
      view?.removeEventListener('resize', fit);
      view?.removeEventListener('scroll', fit);
    });
  }

  ngOnInit(): void {
    this.assistant.use(this.auth.me()!.id, this.shops.shop()!.id);
  }

  protected show(): void {
    this.open.set(true);
    void this.assistant.refresh(this.shops.shop()!.id);
    // The button is a microphone, so it listens at once.
    if (this.canSpeak && this.status()?.enabled) void this.record();
    // On a phone the keyboard would cover the suggestions before they are read.
    else if (!this.phone.matches) setTimeout(() => this.box()?.nativeElement.focus());
  }

  protected close(): void {
    this.cancelRecording();
    this.assistant.stopSpeaking();
    this.open.set(false);
  }

  protected stopSpeaking(): void {
    this.assistant.stopSpeaking();
  }

  protected async record(): Promise<void> {
    if (this.voice() !== 'idle' || this.busy()) return;
    this.assistant.stopSpeaking();
    this.assistant.allowSound();
    this.error.set(null);
    this.voice.set('starting');
    try {
      const recording = await Recording.start();
      // Closed or cancelled while the phone was still asking for the microphone.
      if (this.voice() !== 'starting') return recording.cancel();
      this.recording = recording;
      this.seconds.set(0);
      this.voice.set('listening');
      this.timer = setInterval(() => {
        this.seconds.update(s => s + 1);
        if (this.seconds() >= MAX_SECONDS) void this.finishRecording();
      }, 1000);
    } catch (err) {
      this.voice.set('idle');
      const name = (err as { name?: string }).name;
      this.error.set(
        name === 'NotAllowedError' ? t('Allow the microphone for this site in your browser settings, then try again.')
          : name === 'NotFoundError' ? t('No microphone was found.')
            : t('The microphone could not be started.'));
    }
  }

  protected async finishRecording(): Promise<void> {
    const recording = this.recording;
    if (this.voice() !== 'listening' || !recording) return;
    this.recording = undefined;
    clearInterval(this.timer);
    this.voice.set('writing');
    const shopId = this.shops.shop()!.id;
    let words = '';
    try {
      words = await this.assistant.listen(shopId, await recording.finish());
      if (!words) this.error.set(t('Nothing was heard. Try again, a little closer to the microphone.'));
    } catch (err) {
      this.error.set(errorMessage(err));
    }
    // Cancelled by closing the panel meanwhile.
    if (this.voice() !== 'writing') return;
    this.voice.set('idle');
    if (words) await this.send(words, true);
  }

  protected cancelRecording(): void {
    clearInterval(this.timer);
    this.recording?.cancel();
    this.recording = undefined;
    this.voice.set('idle');
  }

  protected clear(): void {
    this.items.set([]);
    this.error.set(null);
  }

  protected readonly title = cardTitle;
  protected readonly label = rowLabel;
  protected readonly value = rowValue;

  protected confirm(id: string): void {
    void this.assistant.confirm(this.shops.shop()!.id, id);
  }

  protected cancelCard(id: string): void {
    void this.assistant.cancel(this.shops.shop()!.id, id);
  }

  protected targets(item: ChatItem): Target[] {
    return item.links.map(l => target(l, this.isOwner())).filter(x => x !== null);
  }

  protected go(to: Target): void {
    if (this.phone.matches) this.close();
    void this.router.navigate(['/s', this.shops.shop()!.id, ...to.path]);
  }

  protected onEnter(event: Event): void {
    const key = event as KeyboardEvent;
    if (key.shiftKey || key.isComposing) return;
    event.preventDefault();
    void this.send(this.draft());
  }

  protected async send(text: string, spoken = false): Promise<void> {
    const question = text.trim();
    if (!question || this.busy()) return;
    this.draft.set('');
    // Also the box itself: typing and sending within one render would otherwise leave the text in it.
    const box = this.box()?.nativeElement;
    if (box) box.value = '';
    const shopId = this.shops.shop()!.id;
    const answer = await this.assistant.ask(shopId, question, this.screen());
    // Not lost: it is back in the box to send again.
    if (answer === null) {
      if (!this.draft()) this.draft.set(question);
    } else if (spoken && this.open()) {
      await this.assistant.speak(shopId, answer);
    }
  }

  /** The part of the address after the company, such as "inbox/{id}". */
  private screen(): string | null {
    const path = this.router.url.split(/[?#]/)[0].split('/').slice(3).join('/');
    return path || null;
  }
}
