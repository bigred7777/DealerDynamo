import { describe, expect, it } from "vitest";
import * as ui from "./index";

describe("ui index", () => {
  it("re-exports every primitive", () => {
    const names = [
      "Button",
      "Field",
      "TextInput",
      "TextArea",
      "Select",
      "Checkbox",
      "Table",
      "Pill",
      "Dialog",
      "ToastProvider",
      "useToast",
      "Banner",
      "ProgressBar",
      "Spinner",
      "EmptyState",
      "ErrorState",
      "PageHeader",
      "CharacterCount",
    ];
    for (const name of names) {
      expect(ui, name).toHaveProperty(name);
    }
  });
});
