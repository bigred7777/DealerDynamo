import { describe, expect, it } from "vitest";
import { channel } from "../../test/fixtures/tenants";
import { channelText, resultsAnnouncement, showingText } from "./dealerRows";

describe("channelText", () => {
  it("says how many stores are live", () => {
    expect(channelText(channel(3, 5))).toBe("3 of 5 live");
    expect(channelText(channel(5, 5))).toBe("5 of 5 live");
    expect(channelText(channel(1, 1))).toBe("1 of 1 live");
  });

  it("says Not started when none is live, and No stores when there are none", () => {
    expect(channelText(channel(0, 4))).toBe("Not started");
    expect(channelText(channel(0, 0))).toBe("No stores");
  });
});

describe("showingText and resultsAnnouncement", () => {
  it("describes the rows shown", () => {
    expect(showingText(1, 132)).toBe("Showing 1 to 50 of 132");
    expect(showingText(3, 132)).toBe("Showing 101 to 132 of 132");
    expect(showingText(1, 1)).toBe("Showing 1 to 1 of 1");
  });

  it("announces the count, and the page when there is more than one", () => {
    expect(resultsAnnouncement(1, 132)).toBe("132 dealers, page 1 of 3");
    expect(resultsAnnouncement(2, 132)).toBe("132 dealers, page 2 of 3");
    expect(resultsAnnouncement(1, 7)).toBe("7 dealers");
    expect(resultsAnnouncement(1, 1)).toBe("1 dealer");
    expect(resultsAnnouncement(1, 0)).toBe("No dealers match");
  });
});
