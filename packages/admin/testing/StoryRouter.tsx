// A router for stories of components that link (TanStack Router's Link and hooks need one): a memory history at `path`
// under /admin, and whatever the story renders in place of the routes. Never imported by the app.
import { createMemoryHistory, createRootRoute, createRoute, createRouter, RouterProvider } from "@tanstack/react-router";
import { createContext, useContext, useState, type ReactNode } from "react";

const Slot = createContext<ReactNode>(null);
const OutletSlot = createContext<ReactNode>(null);

function SlotView() {
  return <>{useContext(Slot)}</>;
}

function OutletView() {
  return <>{useContext(OutletSlot)}</>;
}

/**
 * Renders `children` as the page at `path` (e.g. "/content"): links resolve, the current section is marked. A layout
 * among the children (Settings) shows `outlet` where its `<Outlet />` is.
 */
export function StoryRouter({ path = "/", outlet = null, children }: { path?: string; outlet?: ReactNode; children: ReactNode }) {
  const [router] = useState(() => {
    const root = createRootRoute({ component: SlotView });
    const any = createRoute({ getParentRoute: () => root, path: "$", component: OutletView });
    return createRouter({ routeTree: root.addChildren([any]), basepath: "/admin", history: createMemoryHistory({ initialEntries: [`/admin${path === "/" ? "/" : path}`] }) });
  });
  return (
    <Slot.Provider value={children}>
      <OutletSlot.Provider value={outlet}>
        <RouterProvider router={router} />
      </OutletSlot.Provider>
    </Slot.Provider>
  );
}
