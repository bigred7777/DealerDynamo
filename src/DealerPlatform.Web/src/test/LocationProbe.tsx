import { useLayoutEffect } from "react";
import { useLocation } from "react-router";

/** Test helper: reports each location the router shows, as path, query string and hash. */
export function LocationProbe({ onLocation }: { onLocation: (location: string, state: unknown) => void }) {
  const location = useLocation();
  useLayoutEffect(() => {
    onLocation(location.pathname + location.search + location.hash, location.state);
  }, [location, onLocation]);
  return null;
}
