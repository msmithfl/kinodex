# Kinodex, self-hosted: one image with the API and the web app it serves (docs/self-hosting.md).
# Built by docker-compose.yml; the Clerk publishable key is baked into the web app at build time.

# --- The web app ---
FROM node:22-alpine AS web
WORKDIR /src
COPY frontend/Kinodex.Client/package.json frontend/Kinodex.Client/package-lock.json ./
RUN npm ci
COPY frontend/Kinodex.Client/ ./
# Empty API address: the API serves the web app, so requests go to the same address
ARG VITE_CLERK_PUBLISHABLE_KEY
ENV VITE_API_URL="" \
    VITE_CLERK_PUBLISHABLE_KEY=${VITE_CLERK_PUBLISHABLE_KEY}
RUN npm run build

# --- The API ---
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS api
WORKDIR /src
COPY backend/Kinodex.Api/Kinodex.Api.csproj backend/Kinodex.Api/
RUN dotnet restore backend/Kinodex.Api/Kinodex.Api.csproj
COPY backend/Kinodex.Api/ backend/Kinodex.Api/
RUN dotnet publish backend/Kinodex.Api/Kinodex.Api.csproj --configuration Release --no-restore --output /app

# --- Together ---
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=api /app ./
COPY --from=web /src/dist ./wwwroot
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Kinodex.Api.dll"]
