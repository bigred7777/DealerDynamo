import { describe, expect, it } from "vitest";
import { defaultNewLeadValues, knownSource, newLeadProblems, newLeadRequest, newLeadSchema, type NewLeadValues } from "./newLeadForm";

const store = "00000000-0000-4000-8000-0000000000c1";
const sources = [
  { id: "00000000-0000-4000-8000-00000000a501", name: "Example Cars Online", category: "Internet" as const },
  { id: "00000000-0000-4000-8000-00000000a502", name: "Phone-up", category: "Phone" as const },
];
const at = new Date("2026-12-18T15:00:00Z");
const values = (overrides: Partial<NewLeadValues> = {}): NewLeadValues => ({
  ...defaultNewLeadValues(store),
  sourceName: "Phone-up",
  lastName: "Sample",
  phone: "(555) 010-0042",
  ...overrides,
});
const issues = (v: NewLeadValues) => {
  const result = newLeadSchema(2027).safeParse(v);
  return result.success ? {} : Object.fromEntries(result.error.issues.map((i) => [i.path.join("."), i.message]));
};

describe("newLeadForm", () => {
  it("Starts on the store, Phone and Sales, with nothing typed and no consent", () => {
    expect(defaultNewLeadValues(store)).toEqual({
      store,
      sourceName: "",
      category: "Phone",
      type: "Sales",
      firstName: "",
      lastName: "",
      email: "",
      phone: "",
      year: "",
      make: "",
      model: "",
      tradeIn: "",
      comments: "",
      consent: false,
      consentChannel: "Sms",
      textShown: "",
    });
  });

  it("A filled form has no problems", () => {
    expect(issues(values())).toEqual({});
  });

  it("Needs a source of 1 to 100 characters", () => {
    expect(issues(values({ sourceName: "   " }))).toEqual({ sourceName: "Enter where the lead came from." });
    expect(issues(values({ sourceName: "x".repeat(101) }))).toEqual({ sourceName: "At most 100 characters." });
    expect(issues(values({ sourceName: ` ${"x".repeat(100)} ` }))).toEqual({});
  });

  it("Needs an email address or a phone number, each whole", () => {
    expect(issues(values({ phone: "", email: "" }))).toEqual({ email: "Enter an email address or a phone number." });
    expect(issues(values({ phone: "", email: "jordan.sample" }))).toEqual({ email: "Enter a whole email address." });
    expect(issues(values({ phone: "010-0042" }))).toEqual({ phone: "Enter a phone number with its area code." });
    expect(issues(values({ phone: "", email: "jordan.sample@example.com" }))).toEqual({});
  });

  it("Limits names, make, model, trade-in and comments as the server and its columns do", () => {
    expect(
      issues(
        values({
          firstName: "x".repeat(101),
          lastName: "x".repeat(101),
          make: "x".repeat(101),
          model: "x".repeat(101),
          tradeIn: "x".repeat(501),
          comments: "x".repeat(4001),
        }),
      ),
    ).toEqual({
      firstName: "At most 100 characters.",
      lastName: "At most 100 characters.",
      make: "At most 100 characters.",
      model: "At most 100 characters.",
      tradeIn: "At most 500 characters.",
      comments: "At most 4000 characters.",
    });
    expect(issues(values({ tradeIn: "x".repeat(500), comments: "x".repeat(4000) }))).toEqual({});
  });

  it.each(["1899", "2028", "20x5", "2025.5"])("Refuses the year %s", (year) => {
    expect(issues(values({ year }))).toEqual({ year: "Enter a year from 1900 to 2027." });
  });

  it("Consent needs the point it is for and what the customer was told", () => {
    expect(issues(values({ consent: true, consentChannel: "Sms", phone: "", email: "jordan.sample@example.com", textShown: "Texts about this car." }))).toEqual({
      phone: "Enter the phone number they agreed to get texts at.",
    });
    expect(issues(values({ consent: true, consentChannel: "Email", textShown: "Email about this car." }))).toEqual({
      email: "Enter the email address they agreed to get email at.",
    });
    expect(issues(values({ consent: true, textShown: "  " }))).toEqual({ textShown: "Write down what you told the customer." });
    expect(issues(values({ consent: true, textShown: "x".repeat(2001) }))).toEqual({ textShown: "At most 2000 characters." });
    // Unchecked: nothing about consent is asked.
    expect(issues(values({ consent: false, consentChannel: "Email", textShown: "" }))).toEqual({});
  });

  it("Builds the request with vehicle and consent null when unused, and no received time", () => {
    expect(newLeadRequest(values({ firstName: " Jordan ", comments: "  " }), sources, at)).toEqual({
      rooftopId: store,
      sourceName: "Phone-up",
      category: "Phone",
      type: "Sales",
      person: { firstName: "Jordan", lastName: "Sample", email: null, phone: "(555) 010-0042", postalCode: null },
      vehicle: null,
      tradeIn: null,
      comments: null,
      consent: null,
    });
  });

  it("Sends the vehicle's year, make and model only, and consent for the form's own point at the clock's time", () => {
    const body = newLeadRequest(
      values({
        email: "jordan.sample@example.com",
        year: "2025",
        make: "Example",
        model: "",
        tradeIn: "2016 sedan",
        comments: "Wants a test drive.",
        consent: true,
        consentChannel: "Email",
        textShown: "We will email you about this car.",
      }),
      sources,
      at,
    );
    expect(body.vehicle).toEqual({ year: 2025, make: "Example", model: null, trim: null, vin: null, stockNumber: null, isNew: null });
    expect(body.tradeIn).toBe("2016 sedan");
    expect(body.comments).toBe("Wants a test drive.");
    expect(body.consent).toEqual({
      channel: "Email",
      contactPoint: "jordan.sample@example.com",
      textShown: "We will email you about this car.",
      capturedAt: "2026-12-18T15:00:00.000Z",
    });
    expect(newLeadRequest(values({ consent: true, consentChannel: "Sms", textShown: "Texts." }), sources, at).consent?.contactPoint).toBe("(555) 010-0042");
  });

  it("A known source sends its own category; a new name sends the chosen one", () => {
    expect(knownSource(" example cars ONLINE ", sources)?.category).toBe("Internet");
    expect(knownSource("Example Cars", sources)).toBeUndefined();
    expect(newLeadRequest(values({ sourceName: "example cars online", category: "Phone" }), sources, at).category).toBe("Internet");
    expect(newLeadRequest(values({ sourceName: "Harbor Fair", category: "Event" }), sources, at)).toMatchObject({ sourceName: "Harbor Fair", category: "Event" });
  });

  it("Puts the server's field errors on their fields in the form's words", () => {
    const sent = values({ consent: true, consentChannel: "Sms", textShown: "Texts." });
    expect(
      newLeadProblems(
        {
          person: ["An email address or a phone number is required."],
          "person.email": ["Not a valid email address."],
          "person.phone": ["Not a valid phone number."],
          "person.firstName": ["At most 100 characters."],
          sourceName: ["Required, at most 100 characters."],
          comments: ["At most 4000 characters."],
          tradeIn: ["At most 500 characters."],
          "consent.textShown": ["Required."],
          "consent.contactPoint": ["Not a valid contact point for the channel."],
          receivedAt: ["Odd."],
        },
        sent,
      ),
    ).toEqual([
      { field: "email", message: "Enter an email address or a phone number." },
      { field: "email", message: "Enter a whole email address." },
      { field: "phone", message: "Enter a phone number with its area code." },
      { field: "firstName", message: "At most 100 characters." },
      { field: "sourceName", message: "Enter where the lead came from, in at most 100 characters." },
      { field: "comments", message: "At most 4000 characters." },
      { field: "tradeIn", message: "At most 500 characters." },
      { field: "textShown", message: "Write down what you told the customer." },
      { field: "phone", message: "Enter the phone number they agreed to get texts at." },
      { line: "Check the form and try again." },
    ]);
    expect(newLeadProblems({ "consent.contactPoint": ["x"] }, values({ consentChannel: "Email" }))).toEqual([
      { field: "email", message: "Enter the email address they agreed to get email at." },
    ]);
  });
});
