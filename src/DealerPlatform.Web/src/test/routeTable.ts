import type { ReactNode } from "react";
import type { RouteObject } from "react-router";

/**
 * Test helper: a copy of `table` with the element of the route whose full path is `path` replaced by `element`. Lets a test put a
 * real page (for example one with a mounted query) at a guarded route without changing the app's route table. Throws if no route
 * has that path, so a renamed route fails the test instead of passing silently.
 */
export function withRouteElement(table: RouteObject[], path: string, element: ReactNode): RouteObject[] {
  const search = { found: false };
  const join = (parent: string, child: string | undefined) => {
    if (child === undefined) return parent;
    if (child.startsWith("/")) return child;
    return `${parent.replace(/\/$/, "")}/${child}`;
  };
  const visit = (routes: RouteObject[], parent: string): RouteObject[] =>
    routes.map((route) => {
      const full = route.index === true ? parent : join(parent, route.path);
      const children = route.children === undefined ? undefined : visit(route.children, full);
      if (route.path !== undefined && full === path) {
        search.found = true;
        return { ...route, element, ...(children === undefined ? {} : { children }) } as RouteObject;
      }
      return children === undefined ? route : ({ ...route, children } as RouteObject);
    });
  const result = visit(table, "");
  if (!search.found) {
    throw new Error(`No route has the path ${path}.`);
  }
  return result;
}

/**
 * Test helper: a copy of `table` with the children of the route whose full path is `path` replaced by `children` (for example the CRM
 * area's routes with stand-in pages under their guards). Throws if no route has that path.
 */
export function withRouteChildren(table: RouteObject[], path: string, children: RouteObject[]): RouteObject[] {
  const search = { found: false };
  const join = (parent: string, child: string | undefined) => {
    if (child === undefined) return parent;
    if (child.startsWith("/")) return child;
    return `${parent.replace(/\/$/, "")}/${child}`;
  };
  const visit = (routes: RouteObject[], parent: string): RouteObject[] =>
    routes.map((route) => {
      const full = route.index === true ? parent : join(parent, route.path);
      if (route.path !== undefined && full === path) {
        search.found = true;
        return { ...route, children } as RouteObject;
      }
      return route.children === undefined ? route : { ...route, children: visit(route.children, full) };
    });
  const result = visit(table, "");
  if (!search.found) {
    throw new Error(`No route has the path ${path}.`);
  }
  return result;
}
