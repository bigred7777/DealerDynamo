import { z } from "zod";

/**
 * Zod without its compiled fast path. Zod 4 probes once whether it may compile code (`new Function`) when the first object schema is
 * built. The API's Content-Security-Policy (`script-src 'self'`) refuses that, and although Zod catches the refusal, the browser
 * still reports a CSP violation and logs an error. `jitless` skips the probe. It must run before any module that builds a schema, so
 * main.tsx imports this file before the app (schemas are built when their modules load).
 */
z.config({ jitless: true });
