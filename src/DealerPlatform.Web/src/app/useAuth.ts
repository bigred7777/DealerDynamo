import { useContext } from "react";
import { AuthContext, type AuthContextValue } from "./authContext";

/** Who is signed in, and the sign-out and refresh actions. Needs an `AuthProvider` above it. */
export function useAuth(): AuthContextValue {
  const value = useContext(AuthContext);
  if (value === undefined) {
    throw new Error("useAuth() needs an AuthProvider above it.");
  }
  return value;
}
