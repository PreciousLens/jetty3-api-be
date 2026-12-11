# Jetty3.Api — Docker (Render / compose / any host)
# Build:  docker build -t jetty3-api .
# Run:    docker run --env-file .env -p 8080:8080 jetty3-api
# Or:     docker compose up -d --build
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Jetty3.Api/Jetty3.Api.csproj Jetty3.Api/
RUN dotnet restore Jetty3.Api/Jetty3.Api.csproj
COPY Jetty3.Api/ Jetty3.Api/
RUN dotnet publish Jetty3.Api/Jetty3.Api.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
# curl used by compose healthcheck
RUN apt-get update && apt-get install -y --no-install-recommends curl \
  && rm -rf /var/lib/apt/lists/*
ENV ASPNETCORE_ENVIRONMENT=Production
ENV ASPNETCORE_URLS=http://0.0.0.0:8080
EXPOSE 8080
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "Jetty3.Api.dll"]
