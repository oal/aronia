// A page stays on screen while the router is on its way to another one (docs/spec/13-admin.md#pages-that-load-when-opened).
// A change of the address a page makes by itself (an effect, a timer, a frame's message) does nothing while it is being
// left: what the person did still goes through.
import { useNavigate, useRouter, useRouterState } from "@tanstack/react-router";
import { useCallback, useRef } from "react";

interface Place {
  status: "pending" | "idle";
  location: { pathname: string };
}

/** An index route's own path ends in a slash, and the address doesn't. */
const bare = (path: string) => path.replace(/\/+$/, "");

/** Whether the router is on its way to another path than `here`, the path the page making the change is at. */
export function leavingForAnotherPath({ status, location }: Place, here: string): boolean {
  return status === "pending" && bare(location.pathname) !== bare(here);
}

/** `navigate` for changes of the address a page makes by itself: it does nothing while the router is on its way to another path. */
export function useAutoNavigate(): ReturnType<typeof useNavigate> {
  const router = useRouter();
  const navigate = useNavigate();
  // The path of the page on screen, which changes as the next page is drawn and not before. A page that just arrived, or
  // one that stays for the next entry, is drawn while the router still finishes that navigation: its own address changes
  // (a new entry opening in Edit) are not it being left.
  const path = useRouterState({ select: (state) => state.matches.at(-1)?.pathname ?? state.location.pathname });
  const here = useRef(path);
  here.current = path;
  return useCallback(
    (options: Parameters<ReturnType<typeof useNavigate>>[0]) => {
      if (leavingForAnotherPath(router.state, here.current)) return Promise.resolve();
      return navigate(options as Parameters<typeof navigate>[0]);
    },
    [router, navigate],
  ) as ReturnType<typeof useNavigate>;
}
