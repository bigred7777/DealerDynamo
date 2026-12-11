import { test as setup } from "@playwright/test";
import { operatorStorageState, productionStorageState, signInAsOperator } from "./support/operator";

// Signs in once as the development operator (enrolling the authenticator the first time) and keeps the cookies for the specs that
// start signed in. Sign-out in the sign-in spec ends only that spec's own session.
// The `setup-production` project runs the same sign-in at the production address and keeps its own file.
setup("sign in as the development operator", async ({ page }, testInfo) => {
  await signInAsOperator(page);
  await page.context().storageState({ path: testInfo.project.name === "setup-production" ? productionStorageState : operatorStorageState });
});
