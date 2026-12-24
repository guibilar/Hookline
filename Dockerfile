FROM node:24-alpine AS dashboard
WORKDIR /src/dashboard
COPY dashboard/package.json dashboard/package-lock.json ./
RUN npm ci
COPY dashboard/ ./
RUN npx ng build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
COPY --from=dashboard /src/src/Hookline.Api/wwwroot src/Hookline.Api/wwwroot
RUN dotnet publish src/Hookline.Api -c Release -o /out/api \
 && dotnet publish src/Hookline.Worker -c Release -o /out/worker \
 && dotnet publish samples/Hookline.Receiver -c Release -o /out/receiver

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS api
WORKDIR /app
COPY --from=build /out/api .
USER $APP_UID
ENTRYPOINT ["dotnet", "Hookline.Api.dll"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS worker
WORKDIR /app
COPY --from=build /out/worker .
USER $APP_UID
ENTRYPOINT ["dotnet", "Hookline.Worker.dll"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS receiver
WORKDIR /app
COPY --from=build /out/receiver .
USER $APP_UID
ENTRYPOINT ["dotnet", "Hookline.Receiver.dll"]
