export const GET = () => new Response("<h1>Page</h1>", { headers: { "Content-Type": "text/html", "Content-Security-Policy": "frame-ancestors 'none'" } });
