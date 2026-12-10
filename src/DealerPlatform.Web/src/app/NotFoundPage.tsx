import { Link } from "react-router";
import { AuthLayout } from "../features/auth/AuthLayout";
import authStyles from "../features/auth/AuthLayout.module.css";
import { PageHeader } from "../ui";
import { LoadingPage } from "./guardViews";
import { paths } from "./paths";
import { Shell } from "./Shell";
import { usePageTitle } from "./usePageTitle";
import { useAuth } from "./useAuth";

const title = "Page not found";

/** The words of the page: they never say whether the address exists for some other kind of account. */
function NotFoundText() {
  return (
    <>
      <p className={authStyles.text}>There is no page at this address. Check the address, or go back to the start.</p>
      <p className={authStyles.text}>
        <Link to={paths.home}>Go to the start page</Link>
      </p>
    </>
  );
}

/** Not found, inside the staff console (in the shell's <main>). Also used for a dealer address whose id is not a dealer id. */
export function NotFoundPage() {
  usePageTitle(title);
  return (
    <>
      <PageHeader title={title} />
      <NotFoundText />
    </>
  );
}

/** Not found, on its own: for anyone who is not staff. */
function BareNotFoundPage() {
  return (
    <AuthLayout title={title}>
      <NotFoundText />
    </AuthLayout>
  );
}

/** The catch-all route: inside the shell for signed-in staff, a bare page for everyone else. Requests nothing. */
export function NotFoundRoute() {
  const auth = useAuth();
  if (auth.state === "loading" || auth.endingSession === true) {
    return <LoadingPage />;
  }
  if (auth.state === "staff") {
    return (
      <Shell>
        <NotFoundPage />
      </Shell>
    );
  }
  return <BareNotFoundPage />;
}
