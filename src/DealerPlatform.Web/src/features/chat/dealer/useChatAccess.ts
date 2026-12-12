import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef } from "react";
import { ApiError, problemType } from "../../../api/problem";
import { chatQueryRoot } from "../../../app/realtimeContext";
import { useAuth } from "../../../app/useAuth";

const tenantAccessDenied = problemType("tenant-access-denied");

const refused = (error: unknown) => error instanceof ApiError && error.status === 403 && error.type === tenantAccessDenied;

/**
 * The dealership's chat area's access, as its reads find it: a chat read refused 403 `tenant-access-denied` (the dealer suspended or
 * closed, or the user no longer active) re-checks who is signed in, once; that answers 403 too, and the guard then shows the
 * access-denied page with "Sign out", as the administration area does.
 */
export function useChatAccess(): void {
  const cache = useQueryClient().getQueryCache();
  const auth = useAuth();
  const rechecked = useRef(false);
  useEffect(() => {
    const check = () => {
      if (rechecked.current) return;
      if (cache.findAll({ queryKey: chatQueryRoot }).some((query) => refused(query.state.error))) {
        rechecked.current = true;
        void auth.refresh();
      }
    };
    check();
    return cache.subscribe(check);
  }, [cache, auth]);
}
