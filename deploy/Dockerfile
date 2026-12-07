FROM node:24-alpine AS build

WORKDIR /app
RUN corepack enable && corepack prepare pnpm@11.7.0 --activate

COPY package.json pnpm-lock.yaml pnpm-workspace.yaml ./
COPY apps/agent/package.json apps/agent/package.json
COPY apps/cli-mcp/package.json apps/cli-mcp/package.json
COPY apps/desktop-ui/package.json apps/desktop-ui/package.json
COPY packages/protocol/package.json packages/protocol/package.json
COPY apps/signaling-server/package.json apps/signaling-server/package.json
RUN pnpm install --frozen-lockfile --filter @nexdesk/signaling-server...

COPY packages/protocol packages/protocol
COPY apps/signaling-server apps/signaling-server
RUN pnpm --filter @nexdesk/protocol build \
    && pnpm --filter @nexdesk/signaling-server build \
    && pnpm install --prod --frozen-lockfile --filter @nexdesk/signaling-server...

FROM node:24-alpine AS runtime
ENV NODE_ENV=production \
    NEXDESK_HOST=:: \
    NEXDESK_PORT=18790 \
    NEXDESK_DATA_DIR=/data
WORKDIR /app
COPY --from=build /app/node_modules ./node_modules
COPY --from=build /app/apps/signaling-server/package.json ./apps/signaling-server/package.json
COPY --from=build /app/apps/signaling-server/dist ./apps/signaling-server/dist
COPY --from=build /app/packages/protocol/package.json ./packages/protocol/package.json
COPY --from=build /app/packages/protocol/dist ./packages/protocol/dist
RUN mkdir -p /data && chown -R node:node /app /data
USER node
EXPOSE 18790/tcp
VOLUME ["/data"]
HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
  CMD node -e "fetch('http://[::1]:18790/health').then(r=>process.exit(r.ok?0:1)).catch(()=>process.exit(1))"
CMD ["node", "apps/signaling-server/dist/index.js"]
