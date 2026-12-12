import { useContext } from "react";
import { usePageTitle } from "../../../app/usePageTitle";
import { PageHeader, type BreadcrumbItem } from "../../../ui";
import { ChatShellContext } from "./chatShellContext";

/** A page's h1 and document title in the chat area, described by the shell's arrival notice when one is shown. */
export function ChatPageHeader({ title, breadcrumb }: { title: string; breadcrumb?: BreadcrumbItem[] }) {
  usePageTitle(title);
  const { noticeId } = useContext(ChatShellContext);
  return <PageHeader title={title} breadcrumb={breadcrumb} describedBy={noticeId} />;
}
