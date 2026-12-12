import { useId, useRef, useState, type KeyboardEvent } from "react";
import { Button, CharacterCount, Field, TextArea } from "../../../ui";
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
  /** Writing is not allowed: this line is shown in place of the box (with the box, read only, if it still holds text). */
  blocked?: string | undefined;
}

/**
 * The text box under a conversation. Enter sends and Shift+Enter makes a new line; Enter never sends while an input method is composing
 * (nor the Enter that ends a composition, as Safari reports it). The box is read only while a send is under way (it keeps focus) and
 * keeps its text on any failure; "Send again" (or Send) sends the same message under the same client id until the text is changed.
 * The count shows from 3,500 characters. The server's two body rules are checked first, so they are said here, not by a refusal.
 */
export function Composer({ voice, attempt, onSend, onEdited, blocked }: ComposerProps) {
  const [text, setText] = useState("");
  const [problem, setProblem] = useState<string | undefined>(undefined);
  const composing = useRef(false);
  /** The composition just ended: Safari's next Enter keydown belongs to it. Cleared by the next key event. */
  const justComposed = useRef(false);
  const countId = useId();
  const sending = attempt?.state === "sending";
  const failure = attempt?.state === "failed" ? attempt.failure : undefined;

  if (blocked !== undefined && text.trim() === "") {
    return <p className={styles.blocked}>{blocked}</p>;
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
  const error = blocked ?? problem ?? (failure === undefined ? undefined : sendFailureWords(failure.kind, voice, failure.retryAfterSeconds));

  return (
    <form
      className={styles.composer}
      onSubmit={(event) => {
        event.preventDefault();
        submit();
      }}
    >
      <Field label={chatWords.label} help={blocked === undefined ? chatWords.help : undefined} error={error}>
        <TextArea
          value={text}
          readOnly={sending || blocked !== undefined}
          aria-describedby={showCount ? countId : undefined}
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
      <CharacterCount id={countId} value={text} max={maxBodyLength} always={showCount} />
      {blocked === undefined && (
        <div className={styles.actions}>
          {failure !== undefined && retryable.has(failure.kind) && (
            <Button variant="secondary" onClick={submit}>
              {chatWords.sendAgain}
            </Button>
          )}
          <Button type="submit" variant="primary" busy={sending}>
            {chatWords.send}
          </Button>
        </div>
      )}
    </form>
  );
}
