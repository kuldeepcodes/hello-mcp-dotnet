# Build and run the MCP server over streamable HTTP.
#
#   docker build -t hello-mcp-server .
#   docker run --rm -p 5099:5099 hello-mcp-server
#   curl http://localhost:5099/healthz
#
# stdio transport is not useful in a container, because the client needs to own
# the process's stdin and stdout; use the HTTP transport instead.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore first so the layer caches until dependencies actually change.
COPY Directory.Build.props Directory.Packages.props global.json ./
COPY src/HelloMcp.Server/HelloMcp.Server.csproj src/HelloMcp.Server/
COPY src/HelloMcp.Chat/HelloMcp.Chat.csproj src/HelloMcp.Chat/
RUN dotnet restore src/HelloMcp.Server/HelloMcp.Server.csproj

COPY src/ src/
RUN dotnet publish src/HelloMcp.Server/HelloMcp.Server.csproj \
        -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# Run unprivileged.
RUN useradd --uid 10001 --create-home --shell /usr/sbin/nologin mcp
USER 10001

COPY --from=build --chown=10001:10001 /app ./

ENV HELLOMCP_HelloMcp__Transport=Http \
    HELLOMCP_HelloMcp__HttpPort=5099 \
    DOTNET_gcServer=1

EXPOSE 5099

HEALTHCHECK --interval=30s --timeout=3s --start-period=10s --retries=3 \
    CMD ["/app/hello-mcp-server", "--help"]

ENTRYPOINT ["/app/hello-mcp-server", "--http"]
