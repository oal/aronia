# The sample host (samples/Example.Cms), built from this repository's source. Build from the repository root:
#   docker build -f deploy/kitchensink/cms.Dockerfile .
FROM docker.io/library/node:24-slim AS admin
RUN npm install -g pnpm@12.4.1
WORKDIR /src
COPY package.json pnpm-lock.yaml pnpm-workspace.yaml tsconfig.base.json ./
COPY packages/ packages/
COPY samples/Example.OpeningHoursEditor/admin/ samples/Example.OpeningHoursEditor/admin/
RUN pnpm install --frozen-lockfile --filter "@aronia-cms/admin..." --filter "@aronia-cms/forms-admin..." --filter "example-opening-hours..."
RUN pnpm --filter "@aronia-cms/admin..." --filter "@aronia-cms/forms-admin..." --filter "example-opening-hours..." build

# The SDK's runtime version must be the one the committed lock files name (Microsoft.NET.ILLink.Tasks follows it, 10.0.16
# now), or the locked restore fails: move this tag when they move. global.json stays out, because it names a feature band
# (10.0.1xx) that has no image of this runtime.
FROM mcr.microsoft.com/dotnet/sdk:10.0.405 AS build
WORKDIR /src
# NuGet audit findings (NU1901-NU1904) stay warnings here, so a new advisory doesn't block a deploy.
# The admin is built in the stage above, so this one needs no Node.
ARG BUILD_PROPS="-p:BuildEmbeddedUi=false -p:ContinuousIntegrationBuild=true -p:WarningsNotAsErrors=NU1901%3BNU1902%3BNU1903%3BNU1904"
COPY Directory.Build.props Directory.Build.targets Directory.Packages.props ./
COPY packaging/nuget/ packaging/nuget/
COPY src/ src/
# The host's own pages embed the admin's fonts and its mark.
COPY packages/admin/src/fonts/ packages/admin/src/fonts/
COPY packages/admin/src/brand/ packages/admin/src/brand/
COPY --from=admin /src/packages/admin/dist/ packages/admin/dist/
COPY --from=admin /src/packages/forms-admin/dist/ packages/forms-admin/dist/
COPY samples/Example.Model/ samples/Example.Model/
COPY samples/Example.OpeningHoursEditor/ samples/Example.OpeningHoursEditor/
COPY --from=admin /src/samples/Example.OpeningHoursEditor/admin/dist/ samples/Example.OpeningHoursEditor/admin/dist/
COPY samples/Example.Cms/ samples/Example.Cms/
# PublishFor compiles the host ahead (ReadyToRun) for the image's platform; restore and publish both take it. TARGETARCH is
# the builder's (amd64 or arm64), and dpkg answers where the builder sets none.
ARG TARGETARCH
RUN arch=${TARGETARCH:-$(dpkg --print-architecture)}; [ "$arch" = arm64 ] || arch=x64; \
    dotnet restore samples/Example.Cms/Example.Cms.csproj -p:PublishFor=linux-$arch $BUILD_PROPS && \
    dotnet publish samples/Example.Cms/Example.Cms.csproj -c Release -o /app --no-restore -p:PublishFor=linux-$arch $BUILD_PROPS

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
# Npgsql loads GSSAPI at startup and logs an error without it.
RUN apt-get update && apt-get install -y --no-install-recommends libgssapi-krb5-2 && rm -rf /var/lib/apt/lists/*
# Uploads live in a volume mounted here; the image runs as the non-root "app" user.
RUN mkdir -p /data/blobs && chown app:app /data/blobs
ENV Blobs__Root=/data/blobs \
    ASPNETCORE_HTTP_PORTS=8080
COPY --from=build /app .
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "Example.Cms.dll"]
