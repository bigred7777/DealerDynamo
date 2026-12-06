# r21: flaky Enrollment_then_2fa_sign_in_works_and_recovery_codes_work_once

## Root cause (test bug, production is correct)
The "replay" assertion (expected 401, got 204) recomputed the code from a later clock reading
(`_api.Time.GetUtcNow().AddSeconds(30)`) instead of reusing the string the earlier sign-in spent.
`ShiftableTimeProvider` is wall clock + offset, so real time keeps flowing. `TestSignIn.CreateAsync` spends the code for step
s1+1 (computed at T1+30). The test then recomputed at T2+30. If a 30 s boundary falls between T1 and T2 (likely under 2-core
suite load, where the test takes seconds), the "replay" is a different, genuinely fresh, in-window code, so
`ReplayProtectedAuthenticatorTokenProvider` correctly accepts it (step > lastUsed) and the endpoint returns 204.
Production check: it rejects `step <= lastUsed` for every candidate step in the drift window, so a used code cannot be
accepted in an adjacent window. No production gap; no shared user (fresh tenant/user per test) or shared TimeProvider (per-test ApiFactory).

## Evidence
Deterministic repro: temporarily inserted `_api.Time.Advance(30s)` (simulated step boundary) before the replay step. The
single test failed with the exact message "expected 401, got 204" at the replay assertion.

## Fix (tests/DealerPlatform.Platform.Tests/Api/AuthTests.cs)
Advance the host clock by PastRevalidation (61 s) so the code is fresh whatever the wall-clock phase, compute ONE code, use it
once on a client (expect 204), then replay the identical string on another (expect 401 InvalidCode). Assertion not weakened.

## Results
- Single test looped 30x with two `yes` CPU hogs on 2 cores: 30/30 pass.
- `dotnet test DealerPlatform.sln`: Crm 121/121, Data 229/229, Platform 387 passed + 1 skipped (pre-existing live Key Vault test, env-gated); 0 failures.
- `dotnet build --no-incremental`: 0 warnings, 0 errors.
