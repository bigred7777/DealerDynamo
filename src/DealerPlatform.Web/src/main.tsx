// Base styles first, so the components' own CSS modules come after them in the bundle and win where both apply.
import "./ui/tokens.css";
import "./styles/global.css";
// Before anything that builds a Zod schema (see the file).
import "./app/zodCsp";
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { App } from "./app/App";
import { ToastProvider } from "./ui";

const container = document.getElementById("root");
if (container === null) {
  throw new Error("The page has no #root element.");
}

createRoot(container).render(
  <StrictMode>
    <ToastProvider>
      <App />
    </ToastProvider>
  </StrictMode>,
);
