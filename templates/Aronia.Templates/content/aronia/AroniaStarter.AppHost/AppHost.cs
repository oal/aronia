// The local dev loop (docs/spec/11-dx-testing.md#the-local-dev-loop): `aspire run` (or `dotnet run` here) starts
//#if (sqlite && razor)
// the host, which renders the site, and the seed. The host keeps its content in a SQLite file (aronia.json's dev.storage says so).
//#elseif (sqlite)
// the host, the seed and aronia codegen --watch, and the front end, wired together. The host keeps its content in a SQLite file
// (aronia.json's dev.storage says so).
//#elseif (razor)
// Postgres with a persistent volume, the host, which renders the site, and the seed.
//#else
// Postgres with a persistent volume, the host, the seed and aronia codegen --watch, and the front end, wired together.
//#endif

var builder = DistributedApplication.CreateBuilder(args);

//#if (tanstack)
var aronia = builder.AddAronia<Projects.AroniaStarterIdentifier_Cms>("cms");
// The remote MCP server (/mcp, in .mcp.json) signs the local developer in. To sign people in through your identity
// provider instead: aronia.WithOidc("https://login.example.com", "aronia", builder.AddParameter("oidc-secret", secret: true));

// The front end gets ARONIA_URL, and the host posts a signed revalidate webhook to it on every publish. It serves the
// site "main", whose origin and preview address (Aronia:Sites:main:Origin and :PreviewUrl) are the front end's address.
// It listens on aronia.json's dev.webPort, so preview links stay the same; the host's port is aronia.json's local
// environment. aronia dev uses the same two. After renaming the site in the model, restart this AppHost and update the
// site name here (aronia dev follows the manifest instead).
builder.AddViteApp("web", "../web")
    .WithNpm(install: true)
    .WithEndpoint("http", endpoint => endpoint.Port = aronia.WebPort)
    .WithAronia(aronia, site: "main");
//#elseif (astro)
var aronia = builder.AddAronia<Projects.AroniaStarterIdentifier_Cms>("cms");
// The remote MCP server (/mcp, in .mcp.json) signs the local developer in. To sign people in through your identity
// provider instead: aronia.WithOidc("https://login.example.com", "aronia", builder.AddParameter("oidc-secret", secret: true));

// The front end (astro dev, its port in PORT) gets ARONIA_URL, and the host posts a signed revalidate webhook to it on
// every publish. It serves the site "main", whose origin and preview address (Aronia:Sites:main:Origin and :PreviewUrl)
// are the front end's address. It listens on aronia.json's dev.webPort, so preview links stay the same; the host's port
// is aronia.json's local environment. aronia dev uses the same two. After renaming the site in the model, restart this
// AppHost and update the site name here (aronia dev follows the manifest instead).
builder.AddJavaScriptApp("web", "../web")
    .WithNpm(install: true)
    .WithHttpEndpoint(port: aronia.WebPort, env: "PORT")
    .WithAronia(aronia, site: "main");
//#elseif (razor)
// The host renders the site itself, on aronia.json's local environment's port, as under aronia dev. No TS types are needed.
builder.AddAronia<Projects.AroniaStarterIdentifier_Cms>("cms", new AroniaResourceOptions { Codegen = false });
// The remote MCP server (/mcp, in .mcp.json) signs the local developer in from its sign-in page; WithOidc(...) names your identity provider.
//#else
// No front end (--frontend none): nothing to generate TS types for.
builder.AddAronia<Projects.AroniaStarterIdentifier_Cms>("cms", new AroniaResourceOptions { Codegen = false });
// The remote MCP server (/mcp, in .mcp.json) signs the local developer in from its sign-in page; WithOidc(...) names your identity provider.
//#endif

builder.Build().Run();
