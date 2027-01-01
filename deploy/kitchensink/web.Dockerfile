# The sample's front end (samples/web) with the workspace packages it uses. Build from the repository root:
#   docker build -f deploy/kitchensink/web.Dockerfile .
FROM docker.io/library/node:24-slim@sha256:57701ab7c5e907b8a28c043c4ae5dad66156fc2016bc05602f07d688cf2c0202 AS build
WORKDIR /app
# One pnpm version for the workspace: package.json's packageManager (CI reads the same field).
COPY package.json ./
RUN npm install -g "$(node -p "require('./package.json').packageManager")"
COPY pnpm-lock.yaml pnpm-workspace.yaml tsconfig.base.json ./
COPY packages/ packages/
COPY samples/web/ samples/web/
RUN pnpm install --frozen-lockfile --filter "example-web..."
RUN pnpm --filter "example-web..." build
# The app with its production dependencies, the workspace packages copied in.
RUN pnpm --filter example-web deploy --legacy --prod /out && rm -rf /out/dist && cp -r samples/web/dist /out/dist

FROM docker.io/library/node:24-slim@sha256:57701ab7c5e907b8a28c043c4ae5dad66156fc2016bc05602f07d688cf2c0202
WORKDIR /app
ENV NODE_ENV=production \
    HOST=0.0.0.0 \
    PORT=3000
COPY --from=build /out/package.json ./
COPY --from=build /out/node_modules ./node_modules
COPY --from=build /out/dist ./dist
USER node
EXPOSE 3000
CMD ["node", "node_modules/srvx/bin/srvx.mjs", "serve", "--prod", "--entry", "./dist/server/server.js", "--static", "../client"]
