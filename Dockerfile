# syntax=docker/dockerfile:1
# Native AOT build of the operator. The final image holds one self-contained binary on a
# chiseled (distroless) Ubuntu base: no shell, no package manager, non-root.
#
# Alpine variant (smaller base, has a shell):
#   docker build --build-arg SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0-alpine3.24-aot \
#                --build-arg RUNTIME_IMAGE=mcr.microsoft.com/dotnet/runtime-deps:11.0-alpine \
#                --build-arg RID=linux-musl-x64 .
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0-resolute-aot
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled

FROM ${SDK_IMAGE} AS build
ARG RID=linux-x64
WORKDIR /src
COPY global.json nuget.config Directory.Build.props Directory.Packages.props ./
COPY src/Operator.Core/Operator.Core.csproj src/Operator.Core/
COPY src/Operator/Operator.csproj src/Operator/
RUN dotnet restore src/Operator/Operator.csproj -r ${RID}
COPY src/ src/
RUN dotnet publish src/Operator/Operator.csproj -c Release -r ${RID} --no-restore -o /app \
    && rm -f /app/*.dbg /app/*.pdb

FROM ${RUNTIME_IMAGE}
WORKDIR /app
COPY --from=build /app/SingletonOperator /app/singleton-operator
# 1654 is the non-root "app" user of the .NET base images; numeric so runAsNonRoot can verify it.
USER 1654:1654
EXPOSE 8080
ENTRYPOINT ["/app/singleton-operator"]
