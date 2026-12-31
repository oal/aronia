import type { APIRoute } from "astro";

export const ALL: APIRoute = ({ request }) =>
  new Response(`endpoint ${request.method} ${new URL(request.url).pathname}`, {
    status: 200,
    headers: { "Content-Type": "text/plain; charset=utf-8" },
  });
