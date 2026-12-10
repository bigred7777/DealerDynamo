import { test as setup } from "@playwright/test";
import { operatorStorageState, signInAsOperator } from "./support/operator";

// Signs in once as the development operator (enrolling the authenticator the first time) and keeps the cookies for the specs that
// start signed in. Sign-out in the sign-in spec ends only that spec's own session.
setup("sign in as the development operator", async ({ page }) => {
  await signInAsOperator(page);
  await page.context().storageState({ path: operatorStorageState });
});
