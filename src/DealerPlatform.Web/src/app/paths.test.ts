import { describe, expect, it } from "vitest";
import { paths, routePatterns } from "./paths";

const id = "00000000-0000-4000-8000-000000000001";
const store = "00000000-0000-4000-9000-000000000002";

describe("paths", () => {
  it("Texting_and_email_tabs_without_a_view_are_unchanged", () => {
    expect(paths.dealerTexting(id)).toBe(`/dealers/${id}/texting`);
    expect(paths.dealerEmail(id)).toBe(`/dealers/${id}/email`);
    expect(paths.dealerTexting(id, {})).toBe(`/dealers/${id}/texting`);
  });

  it("Wizard_view_goes_in_the_query_string_and_empty_values_are_left_out", () => {
    expect(paths.dealerTexting(id, { brand: store, store, step: "carrier-optout" })).toBe(
      `/dealers/${id}/texting?brand=${store}&store=${store}&step=carrier-optout`,
    );
    expect(paths.dealerTexting(id, { step: "brand", brand: undefined, store: "" })).toBe(`/dealers/${id}/texting?step=brand`);
    expect(paths.dealerEmail(id, { step: "a b&c" })).toBe(`/dealers/${id}/email?step=a+b%26c`);
  });

  it("Staff_chat_paths_encode_the_dealer_id_and_start_with_no_server_segment", () => {
    expect(paths.staffChat.inbox).toBe("/chats");
    expect(paths.staffChat.dealer(id)).toBe(`/chats/${id}`);
    expect(paths.staffChat.dealer("a/b")).toBe("/chats/a%2Fb");
    expect(routePatterns.staffChat).toBe("/chats");
    expect(routePatterns.staffChatDealer).toBe("/chats/:tenantId");
    const serverSegments = ["api", "ops", "openapi", "intake", "webhooks", "u", "health", "hubs"];
    for (const path of [paths.staffChat.inbox, paths.staffChat.dealer(id)]) {
      expect(serverSegments).not.toContain(path.split("/")[1]);
    }
  });
});
