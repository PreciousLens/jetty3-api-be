# Jetty3.Api — Render Web Service (Docker)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Jetty3.Api/Jetty3.Api.csproj Jetty3.Api/
RUN dotnet restore Jetty3.Api/Jetty3.Api.csproj
COPY Jetty3.Api/ Jetty3.Api/
RUN dotnet publish Jetty3.Api/Jetty3.Api.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
ENV ASPNETCORE_ENVIRONMENT=Production
ENV ASPNETCORE_URLS=http://0.0.0.0:8080
EXPOSE 8080
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "Jetty3.Api.dll"]
