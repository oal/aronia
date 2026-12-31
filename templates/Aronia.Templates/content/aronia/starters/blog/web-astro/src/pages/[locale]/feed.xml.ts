import type { APIRoute } from "astro";
import { GET as feed } from "../../server/feed";

export const GET: APIRoute = feed;
