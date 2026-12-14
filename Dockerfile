FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Jarvis.slnx ./
COPY src/Jarvis.Core/Jarvis.Core.csproj src/Jarvis.Core/
COPY src/Jarvis.Infrastructure/Jarvis.Infrastructure.csproj src/Jarvis.Infrastructure/
COPY src/Jarvis.Migrations.Sqlite/Jarvis.Migrations.Sqlite.csproj src/Jarvis.Migrations.Sqlite/
COPY src/Jarvis.Migrations.Postgres/Jarvis.Migrations.Postgres.csproj src/Jarvis.Migrations.Postgres/
COPY src/Jarvis.Web/Jarvis.Web.csproj src/Jarvis.Web/
RUN dotnet restore src/Jarvis.Web/Jarvis.Web.csproj
COPY src/ src/
RUN dotnet publish src/Jarvis.Web/Jarvis.Web.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080 \
    Jarvis__DataDirectory=/app/data
RUN mkdir -p /app/data && chown -R app:app /app/data
USER app
EXPOSE 8080
VOLUME /app/data
ENTRYPOINT ["dotnet", "Jarvis.Web.dll"]
