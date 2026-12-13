import { paths } from "../../../app/paths";
import { ErrorState, Spinner } from "../../../ui";
import { useColleagues } from "../chatQueries";
import { chatWords } from "../chatWords";
import { ColleagueList } from "../parts/ColleagueList";
import { ChatPageHeader } from "./ChatPageHeader";
import { useOpenConversation } from "./chatShellContext";
import { never, useChatTiming } from "./chatTiming";
import { dealerWords } from "./dealerWords";

/**
 * `/chat`: the dealership's other users, with status, unread count and last message, ordered unread first, then Online, Away,
 * Offline, then by name (`ColleagueList`). Re-read by the shell every 60 seconds and on a status nudge.
 */
export function ColleaguesPage() {
  const { now } = useChatTiming();
  const colleagues = useColleagues({ every: never });
  useOpenConversation(undefined);
  return (
    <>
      <ChatPageHeader title={dealerWords.colleagues} />
      {colleagues.data !== undefined ? (
        <ColleagueList colleagues={colleagues.data} hrefFor={(c) => paths.chat.colleague(c.userId.toLowerCase())} now={now} />
      ) : colleagues.isError ? (
        <ErrorState title={chatWords.colleaguesFailed} detail={chatWords.loadFailedDetail(colleagues.error)} onRetry={() => void colleagues.refetch()} />
      ) : (
        <Spinner label={dealerWords.loadingColleagues} showLabel />
      )}
    </>
  );
}
