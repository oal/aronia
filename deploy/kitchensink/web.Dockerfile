# The sample's front end (samples/web) with the workspace packages it uses. Build from the repository root:
#   docker build -f deploy/kitchensink/web.Dockerfile .
FROM docker.io/library/node:24-slim AS build
RUN npm install -g pnpm@12.4.1
WORKDIR /app
COPY package.json pnpm-lock.yaml pnpm-workspace.yaml tsconfig.base.json ./
COPY packages/ packages/
COPY samples/web/ samples/web/
RUN pnpm install --frozen-lockfile --filter "example-web..."
RUN pnpm --filter "example-web..." build
# The app with its production dependencies, the workspace packages copied in.
RUN pnpm --filter example-web deploy --legacy --prod /out && rm -rf /out/dist && cp -r samples/web/dist /out/dist

FROM docker.io/library/node:24-slim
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
