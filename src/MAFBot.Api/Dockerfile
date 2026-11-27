FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

COPY src/MAFBot.Api/MAFBot.Api.csproj src/MAFBot.Api/
RUN dotnet restore src/MAFBot.Api/MAFBot.Api.csproj

COPY src/MAFBot.Api/ src/MAFBot.Api/
RUN dotnet publish src/MAFBot.Api/MAFBot.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app

RUN mkdir -p /app/data && chown -R $APP_UID:$APP_UID /app/data
USER $APP_UID

COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8080
ENV ConnectionStrings__DefaultConnection="Data Source=/app/data/mafbot.db"

EXPOSE 8080

ENTRYPOINT ["dotnet", "MAFBot.Api.dll"]
