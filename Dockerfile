# Native AOT build of the operator. The final image holds one self-contained binary on a
# chiseled (distroless) Ubuntu base: no shell, no package manager, non-root.
#
# Multi-architecture: linux/amd64 and linux/arm64. The runtime identifier (RID) comes from the
# TARGETARCH that BuildKit sets for each platform, so one Dockerfile serves both:
#   docker buildx build --platform linux/amd64,linux/arm64 .
# The build stage runs on the target platform, not on $BUILDPLATFORM: Native AOT links with the
# target's clang toolchain and libraries, and cross-linking would need an arm64 sysroot that the SDK
# images do not ship. The release workflow therefore builds each architecture on a native runner;
# a local build for a foreign architecture runs under QEMU (slow, but the same result).
#
# Alpine variant (smaller base, has a shell, musl RID linux-musl-<arch>):
#   docker build --build-arg VARIANT=alpine .
# VARIANT must be chiseled or alpine: it selects the sdk-<VARIANT> and runtime-<VARIANT> stages
# below. Any other value fails before the build starts, when BuildKit cannot resolve the stage
# (it then looks for an image named sdk-<VARIANT> on Docker Hub, which does not exist).
#
# Base images are pinned by digest (the digest of the multi-arch index, so every platform
# resolves through it); the tag is kept for readers and for Dependabot, which updates both.
ARG VARIANT=chiseled

FROM mcr.microsoft.com/dotnet/sdk:11.0-resolute-aot@sha256:dcff5b9a2df3503e29e1c906b9ae75644083efc2d4ee723070320a59c7d153f9 AS sdk-chiseled
FROM mcr.microsoft.com/dotnet/sdk:11.0-alpine3.24-aot@sha256:1de1c702b0960cb44c0272137d2b8856ca1aff207f1b345be1f06d9cd38e650d AS sdk-alpine
FROM mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled@sha256:35afbb04b2c3bef1648e794eec329de7124c1bc492fcfd3e600dbd704e5e8f90 AS runtime-chiseled
FROM mcr.microsoft.com/dotnet/runtime-deps:11.0-alpine@sha256:2e83f615eba9c3f3cdb95d0ea6599ac427589c9cdb1eeb79132954b2dca9a18f AS runtime-alpine

FROM sdk-${VARIANT} AS build
ARG VARIANT
# Set by BuildKit from --platform (or the host's platform). The legacy builder does not set it,
# and the build fails below rather than produce a binary for the wrong architecture.
ARG TARGETARCH
WORKDIR /src
RUN case "${TARGETARCH}" in \
      amd64) arch=x64 ;; \
      arm64) arch=arm64 ;; \
      *) echo "Unsupported TARGETARCH '${TARGETARCH}': build with BuildKit for linux/amd64 or linux/arm64." >&2; exit 1 ;; \
    esac \
    && if [ "${VARIANT}" = alpine ]; then os=linux-musl; else os=linux; fi \
    && echo "${os}-${arch}" > /tmp/rid \
    && echo "RID: $(cat /tmp/rid)"
COPY global.json nuget.config Directory.Build.props Directory.Packages.props ./
COPY src/Operator.Core/Operator.Core.csproj src/Operator.Core/
COPY src/Operator/Operator.csproj src/Operator/
RUN dotnet restore src/Operator/Operator.csproj -r "$(cat /tmp/rid)"
COPY src/ src/
RUN dotnet publish src/Operator/Operator.csproj -c Release -r "$(cat /tmp/rid)" --no-restore -o /app \
    && rm -f /app/*.dbg /app/*.pdb

FROM runtime-${VARIANT}
WORKDIR /app
COPY --from=build /app/SingletonOperator /app/singleton-operator
# 1654 is the non-root "app" user of the .NET base images; numeric so runAsNonRoot can verify it.
USER 1654:1654
EXPOSE 8080
ENTRYPOINT ["/app/singleton-operator"]
