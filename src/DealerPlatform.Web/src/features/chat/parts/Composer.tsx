import { useEffect, useId, useRef, useState, type FocusEvent, type KeyboardEvent } from "react";
import { Button, CharacterCount, Field, TextArea } from "../../../ui";
import shared from "../../../ui/shared.module.css";
import { bodyProblem, countFrom, maxBodyLength, retryable } from "../chatModel";
import { chatWords, sendFailureWords, type ChatVoice } from "../chatWords";
import styles from "./Composer.module.css";
import type { SendAttempt } from "./useConversation";

export interface ComposerProps {
  voice: ChatVoice;
  /** The send under way or the last failed one. */
  attempt: SendAttempt | undefined;
  /** Sends the text; resolves true once it is stored (the box is then cleared). */
  onSend: (text: string) => Promise<boolean>;
  /** The text changed after a failed send: that attempt is dropped. */
  onEdited: () => void;
  /**
   * A failed send kept for the conversation (it may have failed after the person left and came back). Put into the box, with its "not
   * sent" line, only when the box is empty; text the person is typing is never replaced, and the offer waits until the box is empty.
   */
  offered?: SendAttempt | undefined;
  /** The box took `offered`: it becomes the failed attempt. */
  onTakeOffered?: () => void;
  /**
   * Writing is not allowed: this line takes the box's place. If the box still holds unsent text (writing ended with a refused send) the
   * box stays, read only, described by the line (a plain sentence, not an error of the field), with "Discard" to clear it; then the line
   * alone remains.
   */
  blocked?: string | undefined;
}

/**
 * The text box under a conversation. Enter sends and Shift+Enter makes a new line; Enter never sends while an input method is composing
 * (nor the Enter that ends a composition, as Safari reports it). The box is read only while a send is under way (it keeps focus) and
 * keeps its text on any failure; "Send again" (or Send) sends the same message under the same client id until the text is changed.
 * The count shows from 3,500 characters. The server's two body rules are checked first, so they are said here, not by a refusal.
 * When writing ends while focus is in the composer and the control holding it goes, focus moves to the line, not to the page.
 * Writing that ends during the visit (a refused send, a dealer closed meanwhile) is said once in a polite region that is always present,
 * so a screen-reader user who pressed Enter hears why; a refusal is a plain line from the moment it is known, never a field error, and
 * neither a re-read nor "Discard" says it again. Writing not allowed from the start says nothing. Once writing is allowed again, the
 * region is emptied, so writing ending a second time in the same visit is said again.
 */
export function Composer({ voice, attempt, offered, onTakeOffered, onSend, onEdited, blocked: given }: ComposerProps) {
  // A failed send kept from an earlier visit comes back with its text.
  const [text, setText] = useState(() => (attempt?.state === "failed" ? attempt.body : ""));
  const [problem, setProblem] = useState<string | undefined>(undefined);
  const composing = useRef(false);
  /** The composition just ended: Safari's next Enter keydown belongs to it. Cleared by the next key event. */
  const justComposed = useRef(false);
  /** Focus is on one of the composer's controls (kept when that control is removed, which may not fire blur). */
  const focusInside = useRef(false);
  const formRef = useRef<HTMLFormElement>(null);
  const lineRef = useRef<HTMLParagraphElement>(null);
  const boxRef = useRef<HTMLTextAreaElement>(null);
  const countId = useId();
  const lineId = useId();
  const sending = attempt?.state === "sending";
  // A kept send not yet in the box: taken in once the box is empty and nothing is being sent.
  const offeredId = offered?.clientMessageId;
  const offeredBody = offered?.body;
  const showing = attempt?.state === "failed" ? attempt.clientMessageId : undefined;
  const [taken, setTaken] = useState<string | undefined>(undefined);
  // Following the props during render (the accepted pattern): the text goes into the box here, the attempt follows in the effect below.
  if (offeredId !== undefined && offeredBody !== undefined && !sending && showing !== offeredId && taken !== offeredId && text.trim() === "") {
    setText(offeredBody);
    setTaken(offeredId);
  }
  useEffect(() => {
    if (taken !== undefined && showing !== taken) onTakeOffered?.();
  }, [taken, showing, onTakeOffered]);
  const failure = attempt?.state === "failed" ? attempt.failure : undefined;
  // A refusal ends writing from the moment it is known (the conversation's own line may follow after a re-read, in the same words).
  const refusal = failure !== undefined && refusals.has(failure.kind) ? sendFailureWords(failure.kind, voice) : undefined;
  const blocked = given ?? refusal;
  // What the polite region says: set once when writing ends after the box was writable, never for a line there from the start. When the
  // box becomes writable again (a dealer reopened during the visit) it is cleared, so a later end of writing is said once again.
  const [said, setSaid] = useState<string | undefined>(undefined);
  const [wasWritable, setWasWritable] = useState(blocked === undefined);
  // Following the props during render (the accepted pattern).
  if (blocked === undefined) {
    if (!wasWritable) setWasWritable(true);
    if (said !== undefined) setSaid(undefined);
  } else if (wasWritable && said === undefined) {
    setSaid(blocked);
  }
  const lineOnly = blocked !== undefined && text.trim() === "";

  useEffect(() => {
    if (!lineOnly || !focusInside.current) return;
    focusInside.current = false;
    if (document.activeElement === null || document.activeElement === document.body) lineRef.current?.focus();
  }, [lineOnly]);

  const focusEvents = {
    onFocus: () => {
      focusInside.current = true;
    },
    onBlur: (event: FocusEvent<HTMLElement>) => {
      const control = event.currentTarget;
      // Decided once the change is done: a control removed from the page keeps the flag (focus fell to the page because of us).
      queueMicrotask(() => {
        if (control.isConnected) focusInside.current = formRef.current?.contains(document.activeElement) === true;
      });
    },
  };

  // Always the first child, whichever branch renders, so it is never remounted (a remount could say it again).
  const announcer = (
    <p className={shared.visuallyHidden} aria-live="polite">
      {said}
    </p>
  );

  if (lineOnly) {
    return (
      <>
        {announcer}
        <p ref={lineRef} tabIndex={-1} className={styles.blocked}>
          {blocked}
        </p>
      </>
    );
  }

  const submit = () => {
    if (sending || blocked !== undefined) return;
    const rule = bodyProblem(text);
    if (rule !== undefined) {
      setProblem(rule === "empty" ? chatWords.emptyBody : chatWords.tooLong);
      return;
    }
    setProblem(undefined);
    void onSend(text).then((stored) => {
      if (stored) setText("");
    });
  };

  const onKeyDown = (event: KeyboardEvent<HTMLTextAreaElement>) => {
    const endedComposition = justComposed.current;
    justComposed.current = false;
    if (event.key !== "Enter" || event.shiftKey) return;
    if (composing.current || event.nativeEvent.isComposing || endedComposition) return;
    event.preventDefault();
    submit();
  };

  const showCount = text.trim().length >= countFrom;
  const failed = failure === undefined ? undefined : sendFailureWords(failure.kind, voice, failure.retryAfterSeconds);
  const error = blocked === undefined ? (problem ?? failed) : undefined;

  return (
    <>
      {announcer}
      <form
        ref={formRef}
        className={styles.composer}
        onSubmit={(event) => {
          event.preventDefault();
          submit();
        }}
      >
        <Field label={chatWords.label} help={blocked === undefined ? chatWords.help : undefined} error={error}>
          <TextArea
            ref={boxRef}
            value={text}
            readOnly={sending || blocked !== undefined}
            aria-describedby={blocked !== undefined ? lineId : showCount ? countId : undefined}
            {...focusEvents}
            onChange={(event) => {
              const next = event.target.value;
              setText(next);
              setProblem(undefined);
              if (failure !== undefined && attempt !== undefined && next.trim() !== attempt.body) onEdited();
            }}
            onKeyDown={onKeyDown}
            onKeyUp={() => {
              justComposed.current = false;
            }}
            onCompositionStart={() => {
              composing.current = true;
            }}
            onCompositionEnd={() => {
              composing.current = false;
              justComposed.current = true;
            }}
          />
        </Field>
        {blocked !== undefined ? (
          // The same box, kept read only with its unsent text: the line says why.
          <p id={lineId} className={styles.line}>
            {blocked}
          </p>
        ) : (
          <CharacterCount id={countId} value={text} max={maxBodyLength} always={showCount} />
        )}
        <div className={styles.actions}>
          {blocked !== undefined ? (
            <Button
              variant="secondary"
              {...focusEvents}
              onClick={() => {
                setText("");
              }}
            >
              {chatWords.discard}
            </Button>
          ) : (
            <>
              {failure !== undefined && retryable.has(failure.kind) && (
                <Button
                  variant="secondary"
                  {...focusEvents}
                  onClick={() => {
                    // The button goes while the message is sent again: focus goes to the text box first, not to the page.
                    boxRef.current?.focus();
                    submit();
                  }}
                >
                  {chatWords.sendAgain}
                </Button>
              )}
              <Button type="submit" variant="primary" busy={sending} {...focusEvents}>
                {chatWords.send}
              </Button>
            </>
          )}
        </div>
      </form>
    </>
  );
}

/** Refusals that end writing (said as a plain line, not a field error). */
const refusals: ReadonlySet<string> = new Set(["cannotReceive", "closed"]);
