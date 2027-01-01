// A page stays on screen while the router is on its way to another one (docs/spec/13-admin.md#pages-that-load-when-opened).
// A change of the address a page makes by itself (an effect, a timer, a frame's message) does nothing while it is being
// left: what the person did still goes through.
import { useNavigate, useRouter } from "@tanstack/react-router";
import { useCallback, useRef } from "react";

interface Place {
  status: "pending" | "idle";
  location: { pathname: string };
}

/** Whether the router is on its way to another path than `here`, the path the page making the change is at. */
export function leavingForAnotherPath({ status, location }: Place, here: string): boolean {
  return status === "pending" && location.pathname !== here;
}

/** `navigate` for changes of the address a page makes by itself: it does nothing while the router is on its way to another path. */
export function useAutoNavigate(): ReturnType<typeof useNavigate> {
  const router = useRouter();
  const navigate = useNavigate();
  // The path the page is at when it opens. A page that just arrived is rendered while the router still finishes that
  // navigation, and its own address changes (a new entry opening in Edit) are not it being left.
  const here = useRef<string | null>(null);
  if (here.current === null) here.current = router.state.location.pathname;
  return useCallback(
    (options: Parameters<ReturnType<typeof useNavigate>>[0]) => {
      if (leavingForAnotherPath(router.state, here.current!)) return Promise.resolve();
      return navigate(options as Parameters<typeof navigate>[0]);
    },
    [router, navigate],
  ) as ReturnType<typeof useNavigate>;
}
