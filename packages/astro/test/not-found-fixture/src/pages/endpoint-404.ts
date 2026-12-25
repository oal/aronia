const answer = () => new Response(null, { status: 404, headers: { "Cache-Control": "public, max-age=60", "X-Own": "endpoint-404" } });
export const GET = answer;
export const DELETE = answer;
