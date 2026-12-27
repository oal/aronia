import type { Meta, StoryObj } from "@storybook/react-vite";
import { ago, editorHost, inHours } from "../../../testing/fixtures.js";
import { problem, type Handler } from "../../../testing/fakeHost.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { Frame } from "../../components/Shell.js";
import type { PreviewSearch } from "../../editor/preview/address.js";
import { AddressPage } from "./AddressPage.js";

const host = editorHost();

/** A site where the address asked for has no entry. */
const noEntry: Handler = (call) => {
  const path = new URL(call.path, "https://cms.example.com").pathname;
  if (path === "/api/query/v1/sites/main/resolve") return problem(404, "not_found", "route", "No page has this address.", "Check the address.");
  if (path === "/api/authoring/v1/preview-tokens")
    return {
      status: 201,
      body: {
        token: { id: "t1", kind: "preview", name: "Preview", display: "arp_abc…", user: null, client: null, agent: false, scopes: [], roles: [], site: "main", createdAt: ago(1), expiresAt: inHours(0.25), lastUsedAt: null, revokedAt: null },
        secret: "arp_storybookpreviewtoken",
      },
    };
  return host(call);
};

function Address({ search }: { search: PreviewSearch }) {
  return (
    <StoryRouter path="/preview">
      <Frame>
        <AddressPage search={search} />
      </Frame>
    </StoryRouter>
  );
}

/**
 * A page by its address (`/admin/preview`): one with an entry opens the entry on the stage; one without (a search page, a
 * page the site makes itself) shows here, and the bar says so.
 */
const meta = {
  title: "Pages/Page by its address",
  component: Address,
  args: { search: { site: "main", layer: "shared", path: "/search", locale: "en" } },
  parameters: { layout: "fullscreen", fakeHost: noEntry, previewSite: true },
} satisfies Meta<typeof Address>;

export default meta;
type Story = StoryObj<typeof meta>;

export const NoEntry: Story = {};
export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };
/** The link names no site. */
export const NothingToPreview: Story = { args: { search: {} } };
/** The site has no preview address. */
export const NoPreviewAddress: Story = { parameters: { previewSite: false } };
