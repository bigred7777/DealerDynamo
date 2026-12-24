import { describe, expect, it } from "vitest";
import { emptyPerson, personErrors, walkInProblems, walkInRequest } from "./walkInForm";

/** The Log a walk-in form's checks, request and refusals (CRM showroom design 5.3). All people are made up. */
const person = (over: Partial<typeof emptyPerson>) => ({ ...emptyPerson, ...over });
const store = "00000000-0000-4000-8000-0000000000c1";

describe("walkInForm", () => {
  it("A_first_or_last_name_is_enough_and_100_characters_the_most", () => {
    expect(personErrors(emptyPerson)).toEqual({ lastName: "Enter a first or last name." });
    expect(personErrors(person({ firstName: "  " }))).toEqual({ lastName: "Enter a first or last name." });
    expect(personErrors(person({ firstName: "Alex" }))).toEqual({});
    expect(personErrors(person({ lastName: ` ${"x".repeat(100)} ` }))).toEqual({});
    expect(personErrors(person({ firstName: "x".repeat(101), lastName: "x".repeat(101) }))).toEqual({ firstName: "At most 100 characters.", lastName: "At most 100 characters." });
  });

  it("Phone_and_email_are_checked_as_the_customer_forms_check_them", () => {
    expect(personErrors(person({ firstName: "Alex", phone: "555", email: "alex" }))).toEqual({ phone: "Enter a phone number with its area code.", email: "Enter a whole email address." });
    expect(personErrors(person({ firstName: "Alex", phone: "(555) 010-0001", email: "alex@example.com" }))).toEqual({});
  });

  it("An_existing_customer_is_sent_with_newCustomer_null_and_no_opportunity", () => {
    expect(walkInRequest({ storeId: store, customer: { id: "c1" }, upType: "Fresh", salespersonId: "s1" })).toEqual({ rooftopId: store, customerId: "c1", newCustomer: null, upType: "Fresh", salespersonId: "s1" });
  });

  it("A_typed_customer_is_trimmed_and_next_up_sends_no_salesperson", () => {
    expect(walkInRequest({ storeId: store, customer: { person: person({ firstName: " Alex ", email: " alex@example.com " }) }, upType: "BeBack", salespersonId: undefined })).toEqual({
      rooftopId: store,
      customerId: null,
      newCustomer: { firstName: "Alex", lastName: null, phone: null, email: "alex@example.com" },
      upType: "BeBack",
      salespersonId: null,
    });
  });

  it("Each_server_field_error_finds_its_field_and_the_rest_are_other", () => {
    const keys = ["newCustomer.firstName", "newCustomer.lastName", "newCustomer.phone", "newCustomer.email", "salespersonId", "customerId"];
    const errors = Object.fromEntries(keys.map((key) => [key, ["The server's own words."]]));
    expect(walkInProblems(errors, person({ lastName: "x" }))).toEqual({
      fields: {
        firstName: "At most 100 characters.",
        lastName: "At most 100 characters.",
        phone: "Check this number: no phone can have it.",
        email: "Enter a whole email address.",
        person: "This person can no longer take customers here. Choose someone else.",
        customer: "This customer is no longer in DealerDynamo. Choose another.",
      },
      other: false,
    });
    expect(walkInProblems({ "newCustomer.lastName": ["x"] }, emptyPerson).fields).toEqual({ lastName: "Enter a first or last name." });
    expect(walkInProblems({ upType: ["x"] }, emptyPerson)).toEqual({ fields: {}, other: true });
  });
});
