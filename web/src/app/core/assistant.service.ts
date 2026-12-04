import { HttpClient } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { DemoProgress } from './demo-progress';
import { errorMessage } from './api.models';
import { lang } from './i18n';
import { CHANGED } from './resume';
import { Speaker } from './speaker';

export interface AssistantStatus {
  available: boolean;
  enabled: boolean;
  spentThisMonthUsd: number;
  monthlyBudgetUsd: number;
  questionsThisMonth: number;
}

export interface ScreenLink {
  screen: string;
  id: string | null;
}

export interface CardRow {
  label: string;
  value: string;
  type: 'Text' | 'Money' | 'Date' | 'Role';
}

/** A change waiting for the person's button, and what became of it. */
export interface ActionCard {
  id: string;
  kind: string;
  rows: CardRow[];
  expiresAt: string;
  state?: 'working' | 'done' | 'cancelled' | 'failed';
  message?: string;
  /** The invitation link, after confirming one. */
  link?: string | null;
}

export interface ChatItem {
  fromUser: boolean;
  text: string;
  links: ScreenLink[];
  actions?: ActionCard[];
}

/** The API takes this much of the conversation. */
const MOST_HISTORY = 12;
const MOST_CHARS = 4000;
const MOST_SPOKEN = 2000;

/**
 * The conversation of one person in one company. It lives in the page only: it survives moving between
 * screens, and is gone on reload, sign-out or a change of company.
 */
@Injectable({ providedIn: 'root' })
export class AssistantService {
  private readonly http = inject(HttpClient);
  private readonly demo = inject(DemoProgress);
  private owner = '';
  private readonly speaker = new Speaker();
  private speech?: AbortController;

  readonly status = signal<AssistantStatus | null>(null);
  readonly items = signal<ChatItem[]>([]);
  readonly busy = signal(false);
  readonly error = signal<string | null>(null);
  readonly speaking = signal(false);

  /** Call on entering a company; forgets everything said as another person or in another company. */
  use(userId: string, shopId: string): void {
    const next = `${userId}/${shopId}`;
    if (next !== this.owner) {
      this.reset();
      this.owner = next;
    }
    void this.refresh(shopId);
  }

  reset(): void {
    this.stopSpeaking();
    this.owner = '';
    this.status.set(null);
    this.items.set([]);
    this.busy.set(false);
    this.error.set(null);
  }

  async refresh(shopId: string): Promise<void> {
    const owner = this.owner;
    try {
      const status = await firstValueFrom(this.http.get<AssistantStatus>(`/api/shops/${shopId}/assistant`));
      if (owner === this.owner) this.status.set(status);
    } catch {
      // The assistant is extra; the screens work and report errors themselves.
    }
  }

  async setEnabled(shopId: string, enabled: boolean): Promise<void> {
    this.status.set(await firstValueFrom(this.http.put<AssistantStatus>(`/api/shops/${shopId}/assistant`, { enabled })));
  }

  /** The person pressed Confirm. Only this, never anything typed or said, carries a change out. */
  async confirm(shopId: string, id: string): Promise<void> {
    this.card(id, { state: 'working' });
    try {
      const done = await firstValueFrom(
        this.http.post<{ link: string | null }>(`/api/shops/${shopId}/assistant/actions/${id}/confirm`, null));
      this.card(id, { state: 'done', link: done.link });
      window.dispatchEvent(new Event(CHANGED));
    } catch (err) {
      this.card(id, { state: 'failed', message: errorMessage(err) });
    }
  }

  async cancel(shopId: string, id: string): Promise<void> {
    this.card(id, { state: 'cancelled' });
    // If it cannot be told, the card expires by itself.
    await firstValueFrom(this.http.post(`/api/shops/${shopId}/assistant/actions/${id}/cancel`, null)).catch(() => undefined);
  }

  private card(id: string, change: Partial<ActionCard>): void {
    this.items.update(items => items.map(i => i.actions?.some(a => a.id === id)
      ? { ...i, actions: i.actions.map(a => (a.id === id ? { ...a, ...change } : a)) }
      : i));
  }

  /** The words in a recording; empty when nobody was heard. */
  async listen(shopId: string, recording: Blob): Promise<string> {
    const heard = await firstValueFrom(this.http.post<{ text: string }>(
      `/api/shops/${shopId}/assistant/transcriptions`, recording, { headers: { 'Content-Type': 'audio/wav' } }));
    return heard.text;
  }

  /** Call from a tap, so that a later answer may be heard. */
  allowSound(): void {
    this.speaker.unlock();
  }

  /** Reads an answer aloud. The text is on screen either way, so a failure only leaves it unspoken. */
  async speak(shopId: string, text: string): Promise<void> {
    this.stopSpeaking();
    const speech = (this.speech = new AbortController());
    this.speaking.set(true);
    try {
      // fetch, not HttpClient: the audio is played while it is still arriving.
      const response = await fetch(`/api/shops/${shopId}/assistant/speech`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-NightShift': '1' },
        body: JSON.stringify({ text: text.slice(0, MOST_SPOKEN) }),
        signal: speech.signal,
      });
      if (response.ok && response.body) await this.speaker.play(response.body);
    } catch {
      // Stopped, or the connection dropped.
    } finally {
      if (this.speech === speech) this.speaking.set(false);
    }
  }

  stopSpeaking(): void {
    this.speech?.abort();
    this.speech = undefined;
    this.speaker.stop();
    this.speaking.set(false);
  }

  /** The answer, or null when none came; the question is then not part of the conversation and can be sent again. */
  async ask(shopId: string, message: string, screen: string | null): Promise<string | null> {
    if (this.busy()) return null;
    this.stopSpeaking();
    const owner = this.owner;
    const history = this.items()
      .slice(-MOST_HISTORY)
      .map(i => ({ fromUser: i.fromUser, text: (i.text + outcomes(i)).slice(0, MOST_CHARS) }));
    this.items.update(items => [...items, { fromUser: true, text: message, links: [] }]);
    this.busy.set(true);
    this.error.set(null);
    try {
      const reply = await firstValueFrom(this.http.post<{ text: string; links: ScreenLink[]; actions: ActionCard[] }>(
        `/api/shops/${shopId}/assistant/messages`, { message, history, screen, language: lang }));
      if (owner !== this.owner) return null;
      this.items.update(items => [...items, { fromUser: false, text: reply.text, links: reply.links, actions: reply.actions }]);
      this.demo.mark('ask');
      return reply.text;
    } catch (err) {
      if (owner !== this.owner) return null;
      this.items.update(items => items.slice(0, -1));
      this.error.set(errorMessage(err));
      void this.refresh(shopId); // it may just have been switched off
      return null;
    } finally {
      if (owner === this.owner) this.busy.set(false);
    }
  }
}

/** Told to the model with its own earlier answer, so it knows what the person did with its cards. */
function outcomes(item: ChatItem): string {
  const word = { done: 'confirmed and carried out', cancelled: 'cancelled', failed: 'confirmed but refused' } as const;
  return (item.actions ?? [])
    .map(a => `\n(Card ${a.kind}: ${a.state && a.state !== 'working' ? word[a.state] : 'not confirmed'}.)`)
    .join('');
}
