import { useLayoutEffect } from "react";
import { useLocation } from "react-router";

/** Test helper: reports each location the router shows, as path, query string and hash. */
export function LocationProbe({ onLocation }: { onLocation: (location: string) => void }) {
  const location = useLocation();
  useLayoutEffect(() => {
    onLocation(location.pathname + location.search + location.hash);
  }, [location, onLocation]);
  return null;
}
