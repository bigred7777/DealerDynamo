import { useQuery } from "@tanstack/react-query";
import { screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { useId, useState, type SubmitEvent } from "react";
import { describe, expect, it } from "vitest";
import { axe } from "vitest-axe";
import { problemResponse } from "../test/handlers";
import { renderWithProviders } from "../test/render";
import { server } from "../test/server";
import { api } from "./client";
import { ifMatch, readEtag } from "./etag";
import { ApiError, isStaleWrite, problemType, toApiError } from "./problem";
import { useAppMutation } from "./useAppMutation";

function problem(status: number, body: unknown, headers: Record<string, string> = {}): Response {
  return new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/problem+json", ...headers } });
}

describe("toApiError", () => {
  it("Problem_details_become_api_error_with_reason_and_fields", () => {
    const refusal = toApiError(
      problem(409, {
        type: "https://dealer-platform/errors/conflict",
        title: "The keys belong to a different account.",
        status: 409,
        reasonCode: "account-changed",
        correlationId: "00000000-0000-4000-8000-0000000000aa",
      }, { ETag: '"AAAAAAAAB9E="' }),
      {
        type: "https://dealer-platform/errors/conflict",
        title: "The keys belong to a different account.",
        status: 409,
        reasonCode: "account-changed",
        correlationId: "00000000-0000-4000-8000-0000000000aa",
      },
    );
    expect(refusal).toBeInstanceOf(ApiError);
    expect(refusal).toBeInstanceOf(Error);
    expect(refusal).toMatchObject({
      status: 409,
      type: "https://dealer-platform/errors/conflict",
      reasonCode: "account-changed",
      etag: '"AAAAAAAAB9E="',
      correlationId: "00000000-0000-4000-8000-0000000000aa",
      message: "The keys belong to a different account.",
    });
    expect(refusal.fieldErrors).toBeUndefined();

    // The API writes one message per field; ASP.NET's own validation writes a list. Both become lists.
    const invalid = toApiError(problem(400, {}), {
      type: "https://dealer-platform/errors/validation-failed",
      title: "The request is not valid.",
      status: 400,
      errors: { reason: "Required, 1 to 500 characters.", value: ["Too long.", "Not a number."] },
    });
    expect(invalid.status).toBe(400);
    expect(invalid.reasonCode).toBeUndefined();
    expect(invalid.fieldErrors).toEqual({ reason: ["Required, 1 to 500 characters."], value: ["Too long.", "Not a number."] });

    // password-rejected lists the unmet password rules as a bare list: messages, not fields.
    const rejected = toApiError(problem(400, {}), {
      type: "https://dealer-platform/errors/password-rejected",
      title: "The password does not meet the requirements.",
      errors: ["Passwords must be at least 12 characters."],
    });
    expect(rejected.messages).toEqual(["Passwords must be at least 12 characters."]);
    expect(rejected.fieldErrors).toBeUndefined();
    expect(invalid.messages).toBeUndefined();
  });

  it("keeps the problem's detail apart from the message", () => {
    const refusal = toApiError(problem(400, {}), {
      type: "https://dealer-platform/errors/validation-failed",
      title: "The request is not valid.",
      detail: "Unknown plan.",
    });
    expect(refusal.message).toBe("The request is not valid.");
    expect(refusal.serverDetail).toBe("Unknown plan.");
    expect(toApiError(problem(400, {}), { title: "The request is not valid." }).serverDetail).toBeUndefined();
  });

  it("Message_is_safe_to_show", () => {
    // A body that is not a problem document (a proxy's HTML page, an echo of the request) never reaches the message.
    const html = toApiError(new Response("<html>secret-ish</html>", { status: 502 }), "<html>secret-ish</html>");
    expect(html.status).toBe(502);
    expect(html.message).not.toContain("secret-ish");
    expect(html.message.length).toBeGreaterThan(0);

    const stale = toApiError(problem(412, {}), {
      type: "https://dealer-platform/errors/precondition-failed",
      title: "The resource was changed by someone else.",
      status: 412,
    });
    expect(stale.message).toBe("Someone else changed this record after you opened it.");

    const missing = toApiError(problem(428, {}), {
      type: "https://dealer-platform/errors/precondition-required",
      title: "This update needs an If-Match header.",
      status: 428,
    });
    expect(missing.message).not.toContain("If-Match");

    const noBody = toApiError(new Response(null, { status: 403 }), undefined);
    expect(noBody.message.length).toBeGreaterThan(0);
  });

  it("Etag_helpers_read_and_send_the_version", () => {
    expect(ifMatch('"AAAAAAAAB9E="')).toEqual({ "If-Match": '"AAAAAAAAB9E="' });
    expect(readEtag(new Response(null, { headers: { ETag: '"AAAAAAAAB9E="' } }))).toBe('"AAAAAAAAB9E="');
    expect(readEtag(new Response(null))).toBeUndefined();
    expect(isStaleWrite(toApiError(problem(412, {}), { status: 412 }))).toBe(true);
    expect(isStaleWrite(toApiError(problem(409, {}), { status: 409 }))).toBe(false);
    expect(isStaleWrite(new Error("x"))).toBe(false);
  });
});

const tenantId = "00000000-0000-4000-8000-000000000001";

/** A tiny form like the console's: reads a setting with its version, writes it back with If-Match. */
function SettingForm() {
  const inputId = useId();
  const [value, setValue] = useState("");
  const setting = useQuery({
    queryKey: ["ops-settings", tenantId],
    queryFn: async () => {
      const { data, error, response } = await api.GET("/ops/tenants/{tenantId}/settings", { params: { path: { tenantId } } });
      if (data === undefined) {
        throw toApiError(response, error);
      }
      const row = data.find((s) => s.key === "crm.greeting");
      return { value: row?.value ?? "", etag: row?.rowVersion ?? "" };
    },
  });
  const save = useAppMutation({
    mutationFn: async (next: string) => {
      const etag = setting.data?.etag ?? "";
      const { error, response } = await api.PUT("/ops/tenants/{tenantId}/settings/{key}", {
        params: { path: { tenantId, key: "crm.greeting" }, header: ifMatch(etag) },
        body: { value: next, reason: "Test change." },
      });
      if (!response.ok) {
        throw toApiError(response, error);
      }
    },
  });

  function submit(event: SubmitEvent<HTMLFormElement>) {
    event.preventDefault();
    save.mutate(value);
  }

  async function reload() {
    await setting.refetch();
    save.reset();
  }

  return (
    <form onSubmit={submit}>
      <label htmlFor={inputId}>Greeting</label>
      <input id={inputId} value={value} onChange={(e) => { setValue(e.target.value); }} />
      <button type="submit">Save</button>
      {setting.data !== undefined && <p>Current: {setting.data.value}</p>}
      {isStaleWrite(save.error) && (
        <div role="alert">
          <p>{save.error.message} Your changes are still here.</p>
          <button type="button" onClick={() => void reload()}>
            Reload
          </button>
        </div>
      )}
    </form>
  );
}

describe("conflict handling", () => {
  it("Stale_write_offers_reload_and_keeps_input", async () => {
    let version = 1;
    const writes: (string | null)[] = [];
    server.use(
      http.get("/ops/tenants/:tenantId/settings", () =>
        HttpResponse.json([
          {
            key: "crm.greeting",
            value: version === 1 ? "Hello" : "Hi there",
            source: "Tenant",
            editable: true,
            type: "String",
            scope: "Tenant",
            editableBy: "Operator",
            enumValues: null,
            rowVersion: version === 1 ? '"AAAAAAAAB9E="' : '"AAAAAAAAB9I="',
          },
        ]),
      ),
      http.put("/ops/tenants/:tenantId/settings/:key", ({ request }) => {
        writes.push(request.headers.get("If-Match"));
        return problemResponse(412, "precondition-failed", "The resource was changed by someone else.", {
          detail: "Read it again and reapply your change.",
        });
      }),
    );
    const user = userEvent.setup();
    const { container } = renderWithProviders(<SettingForm />);

    expect(await screen.findByText("Current: Hello")).toBeInTheDocument();
    // Someone else saves meanwhile.
    version = 2;
    await user.type(screen.getByLabelText("Greeting"), "Good morning");
    await user.click(screen.getByRole("button", { name: "Save" }));

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Someone else changed this record after you opened it.");
    expect(writes).toEqual(['"AAAAAAAAB9E="']);
    // Nothing was discarded or overwritten: the typed value is still in the field.
    expect(screen.getByLabelText("Greeting")).toHaveValue("Good morning");
    expect(await axe(container)).toHaveNoViolations();

    await user.click(screen.getByRole("button", { name: "Reload" }));
    expect(await screen.findByText("Current: Hi there")).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    });
    expect(screen.getByLabelText("Greeting")).toHaveValue("Good morning");
  });
});

describe("reasonCodeOf", () => {
  it("takes the reasonCode member, else a problem type that is its own reason", async () => {
    const { ApiError, problemType, reasonCodeOf } = await import("./problem");
    expect(reasonCodeOf(new ApiError(409, "x", { reasonCode: "account-changed", type: problemType("conflict") }))).toBe("account-changed");
    expect(reasonCodeOf(new ApiError(409, "x", { type: problemType("tenant-closed") }))).toBe("tenant-closed");
    expect(reasonCodeOf(new ApiError(409, "x", { type: problemType("conflict") }))).toBeUndefined();
  });

  it("Onboarding_refusals_without_a_reason_code_take_their_type_and_keep_the_blocking_step", async () => {
    const { problemType, reasonCodeOf } = await import("./problem");
    const outOfOrder = toApiError(
      problem(409, { type: problemType("onboarding-out-of-order"), title: "An earlier onboarding step is not done.", blockingStep: "brand" }),
      { type: problemType("onboarding-out-of-order"), title: "An earlier onboarding step is not done.", blockingStep: "brand" },
    );
    expect(reasonCodeOf(outOfOrder)).toBe("onboarding-out-of-order");
    expect(outOfOrder.blockingStep).toBe("brand");
    for (const slug of ["onboarding-profile-missing", "onboarding-brand-registered"]) {
      expect(reasonCodeOf(toApiError(problem(409, {}), { type: problemType(slug) }))).toBe(slug);
    }
    // A provisioning action's out-of-order answer names its own code, which wins.
    const action = toApiError(problem(409, {}), { type: problemType("onboarding-out-of-order"), reasonCode: "subaccount-missing", blockingStep: "subaccount" });
    expect(reasonCodeOf(action)).toBe("subaccount-missing");
    expect(action.blockingStep).toBe("subaccount");
    // Other refusals have no blocking step.
    expect(toApiError(problem(409, {}), { type: problemType("conflict") }).blockingStep).toBeUndefined();
  });

  it("Webhook_refusals_keep_their_hosts_as_data_and_nothing_else", async () => {
    const { problemType } = await import("./problem");
    const refused = toApiError(problem(409, {}), {
      type: problemType("provisioning-failed"),
      reasonCode: "webhooks-would-be-replaced",
      webhookHosts: [{ host: "crm.example.com", ours: false }, { host: "hooks.example.org", ours: true }, { url: "https://x.example.com/?k=1" }, "text"],
    });
    expect(refused.webhookHosts).toEqual([
      { host: "crm.example.com", ours: false },
      { host: "hooks.example.org", ours: true },
    ]);
    expect(toApiError(problem(409, {}), { type: problemType("conflict") }).webhookHosts).toBeUndefined();
  });

  it("Send_refusals_keep_the_earliest_time_and_the_consent_reason_and_nothing_else", () => {
    const quiet = toApiError(problem(409, {}), { type: problemType("quiet-hours"), notBefore: "2026-12-19T13:00:00Z" });
    expect(quiet.notBefore).toBe("2026-12-19T13:00:00Z");
    expect(quiet.consentReason).toBeUndefined();
    const consent = toApiError(problem(409, {}), { type: problemType("sms-no-optin"), reason: "sms-no-optin" });
    expect(consent.consentReason).toBe("sms-no-optin");
    // Not an instant, or not a short slug: dropped.
    const odd = toApiError(problem(409, {}), { type: problemType("quiet-hours"), notBefore: "tomorrow", reason: "Jordan Sample opted out" });
    expect(odd.notBefore).toBeUndefined();
    expect(odd.consentReason).toBeUndefined();
  });
});

