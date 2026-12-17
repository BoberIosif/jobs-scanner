# Image for the UI container and for scans (compose.yaml locally, server/compose.yaml in production).
# Data files are not baked in: the app folder is mounted at /data.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY JobsScanner.csproj ./
RUN dotnet restore
COPY . ./
RUN dotnet publish -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /data
COPY --from=build /app /app
ENV TZ=Europe/Kyiv
EXPOSE 5177
# /data = the jobs-scanner folder on the host: profiles.json, tags.json, filter-rules.md, wwwroot/
ENTRYPOINT ["dotnet", "/app/JobsScanner.dll", "--ui", "--lan", "--no-browser"]
