# The sample host (samples/Example.Cms), built from this repository's source. Build from the repository root:
#   docker build -f deploy/kitchensink/cms.Dockerfile .
FROM docker.io/library/node:24-slim@sha256:57701ab7c5e907b8a28c043c4ae5dad66156fc2016bc05602f07d688cf2c0202 AS admin
WORKDIR /src
# One pnpm version for the workspace: package.json's packageManager (CI reads the same field).
COPY package.json ./
RUN npm install -g "$(node -p "require('./package.json').packageManager")"
COPY pnpm-lock.yaml pnpm-workspace.yaml tsconfig.base.json ./
COPY packages/ packages/
COPY samples/Example.OpeningHoursEditor/admin/ samples/Example.OpeningHoursEditor/admin/
RUN pnpm install --frozen-lockfile --filter "@aronia-cms/admin..." --filter "@aronia-cms/forms-admin..." --filter "example-opening-hours..."
RUN pnpm --filter "@aronia-cms/admin..." --filter "@aronia-cms/forms-admin..." --filter "example-opening-hours..." build

# The SDK's runtime version must be the one the committed lock files name (Microsoft.NET.ILLink.Tasks follows it, 10.0.16
# now), or the locked restore fails: move this tag when they move. global.json stays out, because it names a feature band
# (10.0.1xx) that has no image of this runtime.
FROM mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /src
# The admin is built in the stage above, so this one needs no Node. Warnings stay errors, NuGet audit findings too.
ARG BUILD_PROPS="-p:BuildEmbeddedUi=false -p:ContinuousIntegrationBuild=true"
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

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb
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
