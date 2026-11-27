FROM node:24-alpine AS build
WORKDIR /app

RUN corepack enable

COPY src/mafbot-web/package.json src/mafbot-web/pnpm-lock.yaml ./
RUN pnpm install --frozen-lockfile

COPY src/mafbot-web/ ./
RUN pnpm build

FROM nginx:1.27-alpine AS runtime
COPY src/mafbot-web/nginx.conf /etc/nginx/conf.d/default.conf
COPY --from=build /app/dist /usr/share/nginx/html

EXPOSE 80
