import { describe, expect, it } from "vitest";
import {
  dealerListSearch,
  dealerPageSize,
  defaultDealerListView,
  hasFilters,
  lastPageOf,
  normaliseSearch,
  parseDealerListParams,
  searchDebounceMs,
  tenantListQuery,
} from "./dealerListParams";

const parse = (search: string) => parseDealerListParams(new URLSearchParams(search));

describe("parseDealerListParams", () => {
  it("reads every value", () => {
    expect(parse("?q=harbor&status=Suspended&closed=1&page=3")).toEqual({ q: "harbor", status: "Suspended", closed: true, page: 3 });
  });

  it("gives the defaults for an empty query string", () => {
    expect(parse("")).toEqual(defaultDealerListView);
    expect(defaultDealerListView).toEqual({ q: "", status: "All", closed: false, page: 1 });
  });

  it("falls back to defaults for unknown or malformed values", () => {
    for (const page of ["0", "-1", "abc", "1.5", "2e3", "", " 2", "0x10"]) {
      expect(parse(`?page=${encodeURIComponent(page)}`).page).toBe(1);
    }
    for (const status of ["bogus", "All", "", "Trial,Active", "1"]) {
      expect(parse(`?status=${encodeURIComponent(status)}`).status).toBe("All");
    }
    for (const closed of ["0", "yes", "true", ""]) {
      expect(parse(`?closed=${closed}`).closed).toBe(false);
    }
  });

  it("accepts a status in any letter case", () => {
    expect(parse("?status=trial").status).toBe("Trial");
    expect(parse("?status=CLOSED").status).toBe("Closed");
  });

  it("caps a very large page", () => {
    expect(parse("?page=99999999999").page).toBe(1_000_000);
  });

  it("trims the search and caps it at 100 characters", () => {
    expect(parse("?q=%20%20lake%20").q).toBe("lake");
    expect(parse(`?q=${"a".repeat(150)}`).q).toHaveLength(100);
    expect(normaliseSearch(`  ${"b".repeat(120)}  `)).toBe("b".repeat(100));
  });
});

describe("dealerListSearch", () => {
  it("leaves out defaults", () => {
    expect(dealerListSearch(defaultDealerListView)).toBe("");
    expect(dealerListSearch({ q: "", status: "All", closed: false, page: 1 })).toBe("");
  });

  it("writes q, status, closed and page in that order", () => {
    expect(dealerListSearch({ q: "lake side", status: "Trial", closed: true, page: 2 })).toBe("?q=lake+side&status=Trial&closed=1&page=2");
  });

  it("round-trips", () => {
    const view = { q: "a&b=c", status: "Closed", closed: false, page: 7 } as const;
    expect(parse(dealerListSearch(view))).toEqual(view);
  });
});

describe("tenantListQuery", () => {
  it("asks for the first page of 50 with nothing else by default", () => {
    expect(tenantListQuery(defaultDealerListView)).toEqual({ skip: 0, take: dealerPageSize });
    expect(dealerPageSize).toBe(50);
    expect(searchDebounceMs).toBe(300);
  });

  it("maps the view to the API's parameters", () => {
    expect(tenantListQuery({ q: "lake", status: "Active", closed: true, page: 3 })).toEqual({
      search: "lake",
      status: "Active",
      includeClosed: true,
      skip: 100,
      take: 50,
    });
  });

  it("includes closed dealers whenever the status is Closed", () => {
    expect(tenantListQuery({ q: "", status: "Closed", closed: false, page: 1 })).toEqual({
      status: "Closed",
      includeClosed: true,
      skip: 0,
      take: 50,
    });
  });
});

describe("hasFilters and lastPageOf", () => {
  it("counts search and status as filters; Show closed only widens the list, so it is not one", () => {
    expect(hasFilters(defaultDealerListView)).toBe(false);
    expect(hasFilters({ ...defaultDealerListView, q: "x" })).toBe(true);
    expect(hasFilters({ ...defaultDealerListView, status: "Trial" })).toBe(true);
    expect(hasFilters({ ...defaultDealerListView, closed: true })).toBe(false);
    expect(hasFilters({ ...defaultDealerListView, page: 4 })).toBe(false);
  });

  it("gives the last page that exists, at least 1", () => {
    expect(lastPageOf(0)).toBe(1);
    expect(lastPageOf(1)).toBe(1);
    expect(lastPageOf(50)).toBe(1);
    expect(lastPageOf(51)).toBe(2);
    expect(lastPageOf(132)).toBe(3);
  });
});
