# RingHawk Server — docker build -f server/Dockerfile -t ringhawk-server .   (from the repository root)
# The build runs on the machine's own platform; the output is portable .NET, so one build serves x64 and ARM64 images.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY server/RingHawk.Core/RingHawk.Core.csproj server/RingHawk.Core/
COPY server/RingHawk.Server/RingHawk.Server.csproj server/RingHawk.Server/
RUN dotnet restore server/RingHawk.Server/RingHawk.Server.csproj
COPY server/ server/
COPY assets/ringhawk.ico assets/
RUN dotnet publish server/RingHawk.Server/RingHawk.Server.csproj -c Release -o /app --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0
LABEL org.opencontainers.image.title="RingHawk Server" \
      org.opencontainers.image.description="Self-hosted server for RingHawk: end-to-end encrypted chats, voice and video calls, meetings and voicemail, with a web panel." \
      org.opencontainers.image.vendor="Bytehawk Studio" \
      org.opencontainers.image.source="https://github.com/adamglassner/waylo"
WORKDIR /app
COPY --from=build /app .
ENV RH_DATA=/data RH_PORT=8590
VOLUME /data
EXPOSE 8590
HEALTHCHECK --interval=30s --timeout=5s --start-period=15s CMD ["dotnet", "RingHawkServer.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "RingHawkServer.dll"]
