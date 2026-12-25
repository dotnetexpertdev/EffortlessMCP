# Build from the folder above: docker build -f deploy/Dockerfile -t mcponce .
FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
WORKDIR /src
COPY .editorconfig global.json Directory.Build.props Directory.Packages.props ./
COPY src/ src/
ARG TARGETARCH=amd64
RUN dotnet publish src/MCPOnce -c Release -r linux-$([ "$TARGETARCH" = arm64 ] && echo arm64 || echo x64) -p:PublishSingleFile=true -p:RestoreLockedMode=true -o /out && mkdir /data

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble
COPY --from=build /out/ /usr/local/bin/
COPY LICENSE NOTICE /licenses/
COPY --from=build --chown=$APP_UID:$APP_UID --chmod=700 /data /data
USER $APP_UID
ENV MCPONCE_DATA=/data MCPONCE_PORT=8080 MCPONCE_BIND=0.0.0.0
VOLUME /data
EXPOSE 8080
ENTRYPOINT ["/usr/local/bin/mcponce"]
CMD ["start"]
