/**
 * An in-memory BroadcastChannel for tests, installed for every browser-environment test (see setup.ts) so no test talks to a real
 * channel. As the real one: a message goes to every other open channel of the same name, never to the one that posted it, and
 * arrives later, not inside `postMessage`.
 */
const open = new Set<FakeBroadcastChannel>();

/** Every message posted since the last reset: the channel name and the data. */
export const postedMessages: { name: string; data: unknown }[] = [];

export class FakeBroadcastChannel {
  readonly name: string;
  onmessage: ((event: MessageEvent<unknown>) => void) | null = null;
  private closed = false;

  constructor(name: string) {
    this.name = name;
    open.add(this);
  }

  postMessage(data: unknown): void {
    if (this.closed) {
      throw new Error("The channel is closed.");
    }
    postedMessages.push({ name: this.name, data });
    for (const other of open) {
      if (other !== this && other.name === this.name) {
        setTimeout(() => {
          if (!other.closed) {
            other.onmessage?.(new MessageEvent("message", { data }));
          }
        }, 0);
      }
    }
  }

  close(): void {
    this.closed = true;
    open.delete(this);
  }
}

/** Closes every open fake channel and forgets the posted messages. */
export function resetFakeBroadcastChannels(): void {
  for (const channel of [...open]) {
    channel.close();
  }
  postedMessages.length = 0;
}
