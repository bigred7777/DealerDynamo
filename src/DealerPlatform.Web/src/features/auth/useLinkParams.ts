import { useEffect, useState } from "react";
import { useLocation, useNavigate } from "react-router";

/**
 * Reads the named parameters of an emailed link (a reset or invite token, the address it was sent to) from the query string once,
 * keeps them in this component's memory only, and straight after the first render replaces the history entry with the same page
 * without its query string. That happens before any request and before the person can send anything, so the token never stays in
 * the address bar, the history or a later Referer. A reload after that finds no token, and the page shows its "link does not
 * work" message.
 */
export function useLinkParams<Name extends string>(names: readonly Name[]): Partial<Record<Name, string>> {
  const location = useLocation();
  const navigate = useNavigate();
  const [params] = useState(() => {
    const query = new URLSearchParams(location.search);
    const found: Partial<Record<Name, string>> = {};
    for (const name of names) {
      const value = query.get(name)?.trim();
      if (value !== undefined && value !== "") {
        found[name] = value;
      }
    }
    return found;
  });

  // A passive effect, not a layout effect: on the app's first render the router starts listening to its history in its own layout
  // effect, which runs after this component's; a replace made before then would change the history but not the router.
  useEffect(() => {
    if (location.search !== "") {
      void navigate({ pathname: location.pathname, search: "", hash: location.hash }, { replace: true });
    }
  }, [location.pathname, location.search, location.hash, navigate]);

  return params;
}
