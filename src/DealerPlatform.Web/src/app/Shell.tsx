import type { ReactNode } from "react";
import { Outlet } from "react-router";
import { ComingMenuItem, ConsoleFrame, MenuLink } from "./ConsoleFrame";
import { SignOutButton } from "./guardViews";
import { paths } from "./paths";
import styles from "./Shell.module.css";
import { useAuth } from "./useAuth";

/**
 * The staff console's frame (`ConsoleFrame`): the side menu (Dealers; Chat, not available yet), the signed-in operator's email and
 * "Sign out", and the <main> the pages render into (`children`, else the matched child route). Focus on a change of page, the skip
 * link and the first-page rule are the frame's (see `ConsoleFrame`). Used as the layout route of the staff routes, inside
 * `RequireStaff`.
 */
export function Shell({ children }: { children?: ReactNode }) {
  const { operator } = useAuth();
  return (
    <ConsoleFrame
      product={
        <>
          DealerDynamo <span className={styles.productArea}>Staff</span>
        </>
      }
      menu={
        <>
          <li>
            <MenuLink to={paths.dealers}>Dealers</MenuLink>
          </li>
          <li>
            {/* Not a link: there is nothing to open yet. */}
            <ComingMenuItem>Chat (coming)</ComingMenuItem>
          </li>
        </>
      }
      account={
        <>
          {operator?.email !== null && operator?.email !== undefined && (
            <p className={styles.signedInAs}>
              Signed in as <span className={styles.email}>{operator.email}</span>
            </p>
          )}
          <SignOutButton />
        </>
      }
    >
      {children ?? <Outlet />}
    </ConsoleFrame>
  );
}
