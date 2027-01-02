# --platform=$BUILDPLATFORM pins the build stages to the host's native architecture instead of
# buildx's target platform(s), so nothing builds under qemu emulation. Frontend produces
# platform-independent assets once; backend cross-compiles ReadyToRun native code per TARGETARCH
# via crossgen2 on the host architecture. Only the final runtime stage runs on TARGETPLATFORM.
# ---- Frontend build ----
FROM --platform=$BUILDPLATFORM node:24-alpine AS frontend
WORKDIR /src/frontend
COPY frontend/package.json frontend/package-lock.json ./
# The cache mounts here and on the restore below keep downloaded packages on the build machine
# between builds, so a lockfile change only fetches what changed. CI's gha cache does not carry
# them, which only costs it the download it did anyway.
RUN --mount=type=cache,id=maki-npm,target=/root/.npm npm ci
COPY frontend/ ./
# The message catalogs live at the repo root, not under frontend/, because the API embeds the same
# files. lingui.config.js reaches ../locales, and src/i18n.ts imports each catalog through the
# `@locales` alias that vite.config.ts and tsconfig.app.json both point at that same directory, so
# the build fails without this. It has to land at /src/locales specifically: the alias resolves one
# directory above the package, and WORKDIR here is /src/frontend.
COPY locales/ /src/locales/
RUN npm run build
# Vite emits one lazily-imported catalog-<locale>-*.js chunk per locale from those imports (named in
# vite.config.ts, since client-*.js would also match any other module called client), so whether the
# catalogs actually made it into the bundle is countable. Worth counting because the failure is
# silent in the direction that matters: a bundle missing them still builds, still serves, and
# still answers every string in English. Counted against the locale directories rather than a
# hardcoded number so adding a language cannot leave this checking the old count.
RUN expected="$(ls -1d /src/locales/*/ | wc -l)" \
    && actual="$(ls -1 dist/assets/catalog-*.js 2>/dev/null | wc -l)" \
    && if [ "$actual" -ne "$expected" ]; then \
         echo "Expected $expected compiled client catalogs in the bundle, found $actual." >&2; \
         exit 1; \
       fi

# ---- Backend build ----
# Framework-dependent ReadyToRun publish per TARGETARCH, cross-compiled natively on $BUILDPLATFORM
# via crossgen2 (no qemu). Shipping precompiled native code inside the assemblies moves most code
# pages from dirty anonymous JIT memory (rwxp) to clean file-backed pages that stay out of docker
# stats and can be reclaimed by the kernel without swap. Combined with TieredCompilation=false in
# Maki.Api.csproj, paired cold-cgroup runs measured 26 MiB less anonymous memory after a visit
# (32 MiB at boot) and 7% less CPU, for about 60-70 MB more uncompressed assembly size.
# A RID publish also places only the target architecture's native libraries (libvips, onnxruntime,
# sqlite, pdfium) flat beside Maki.Api.dll instead of shipping ~225 MB of unused OS/arch folders.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS backend
ARG TARGETARCH
WORKDIR /src
COPY Directory.Build.props ./
COPY Maki.sln ./
COPY src/ src/
COPY tests/ tests/
# Imported by Maki.Api.csproj. It only fetches libjxl on Windows; this image gets it from the libjxl stage.
COPY distribution/libjxl/LibJxl.targets distribution/libjxl/
# Maki.Api embeds locales/*/server.po as resources; see the EmbeddedResource item in Maki.Api.csproj.
COPY locales/ locales/

# src/ is copied above, so this layer reruns on every code change; the mount is what makes that cheap.
# publish needs the same mount because it reads the packages from that folder.
RUN --mount=type=cache,id=maki-nuget,target=/root/.nuget/packages,sharing=locked \
    case "$TARGETARCH" in \
      amd64) rid=linux-x64 ;; \
      arm64) rid=linux-arm64 ;; \
      *) echo "unknown TARGETARCH: $TARGETARCH" >&2; exit 1 ;; \
    esac \
    && dotnet restore src/Maki.Api/Maki.Api.csproj -r "$rid" /p:PublishReadyToRun=true

# .dockerignore excludes .git, so the version cannot be derived from a tag in here. CI computes it
# from the ref and passes it down. A plain `docker build` gets the -dev default from
# Directory.Build.props, which is the intended tell for an unofficial image. A declared build arg is
# part of the cache key of every RUN after it, and every nightly passes a new version, so declare
# these as late as possible in each stage.
ARG VERSION
ARG SOURCE_COMMIT
RUN --mount=type=cache,id=maki-nuget,target=/root/.nuget/packages,sharing=locked \
    case "$TARGETARCH" in \
      amd64) rid=linux-x64 openvino=true ;; \
      arm64) rid=linux-arm64 openvino=false ;; \
      *) echo "unknown TARGETARCH: $TARGETARCH" >&2; exit 1 ;; \
    esac \
    && dotnet publish src/Maki.Api/Maki.Api.csproj -c Release -r "$rid" --no-self-contained \
      -o /app/publish /p:UseAppHost=false /p:PublishReadyToRun=true /p:MakiOpenVinoBundled=$openvino /p:MakiSevenZipBundled=true \
      ${VERSION:+/p:Version=$VERSION} \
      ${VERSION:+/p:InformationalVersion=$VERSION${SOURCE_COMMIT:++$SOURCE_COMMIT}}
# Same check for the other half of the catalogs: the EmbeddedResource item names each one
# Maki.Locales.<locale>.po, so the assembly manifest carries those names and a publish that
# embedded nothing is visible here rather than as an English-only container months later.
RUN expected="$(ls -1d locales/*/ | wc -l)" \
    && actual="$(grep -a -o 'Maki\.Locales\.[A-Za-z-]*\.po' /app/publish/Maki.Api.dll | sort -u | wc -l)" \
    && if [ "$actual" -ne "$expected" ]; then \
         echo "Expected $expected server catalogs embedded in Maki.Api.dll, found $actual." >&2; \
         exit 1; \
       fi

# ---- libjxl ----
# The upscaler writes colour pages as JPEG XL through libjxl, which neither the bundled libvips nor
# Ubuntu 24.04 (0.7, from 2022) provides in a usable version. Built on $BUILDPLATFORM and
# cross-compiled for arm64: compiling it under qemu takes far longer. Nothing here depends on the
# app's source, so the layer stays cached until build.sh changes.
FROM --platform=$BUILDPLATFORM ubuntu:24.04 AS libjxl
ARG TARGETARCH
ARG BUILDARCH
RUN apt-get update \
    && case "$TARGETARCH" in \
         amd64|arm64) ;; \
         *) echo "unknown TARGETARCH: $TARGETARCH" >&2; exit 1 ;; \
       esac \
    && if [ "$TARGETARCH" = "$BUILDARCH" ]; then compiler=g++; \
       elif [ "$TARGETARCH" = arm64 ]; then compiler=g++-aarch64-linux-gnu; \
       else compiler=g++-x86-64-linux-gnu; fi \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends git ca-certificates cmake ninja-build binutils "$compiler" \
    && rm -rf /var/lib/apt/lists/*
COPY distribution/libjxl/build.sh /libjxl/build.sh
RUN if [ "$TARGETARCH" = "$BUILDARCH" ]; then \
      bash /libjxl/build.sh /out; \
    elif [ "$TARGETARCH" = arm64 ]; then \
      bash /libjxl/build.sh /out -DCMAKE_SYSTEM_NAME=Linux -DCMAKE_SYSTEM_PROCESSOR=aarch64 \
        -DCMAKE_C_COMPILER=aarch64-linux-gnu-gcc -DCMAKE_CXX_COMPILER=aarch64-linux-gnu-g++; \
    else \
      bash /libjxl/build.sh /out -DCMAKE_SYSTEM_NAME=Linux -DCMAKE_SYSTEM_PROCESSOR=x86_64 \
        -DCMAKE_C_COMPILER=x86_64-linux-gnu-gcc -DCMAKE_CXX_COMPILER=x86_64-linux-gnu-g++; \
    fi

# ---- OpenVINO (amd64 only) ----
# The upscaler runs Maki 2x on OpenVINO's CPU plugin where a child process proved it works
# (UpscaleProbe). Only linux/amd64 gets the libraries; arm64's /out stays empty, so the COPY below
# adds nothing there. fetch.sh checks the wheel's pinned SHA-256 (pins.env) before unpacking it. The
# backend stage's amd64 publish passes MakiOpenVinoBundled, so --selftest requires the folder there.
FROM --platform=$BUILDPLATFORM alpine:3.24 AS openvino
ARG TARGETARCH
COPY distribution/openvino/pins.env distribution/openvino/fetch.sh /src/
RUN mkdir /out \
    && if [ "$TARGETARCH" = "amd64" ]; then \
         apk add --no-cache curl unzip \
         && sh /src/fetch.sh linux-x64 /out/openvino; \
       fi

# ---- 7-Zip (amd64 and arm64) ----
# Native 7z and RAR archive repacking runs 7zzs in a short-lived child process so large LZMA and
# RAR5 dictionaries stay off Maki's managed LOH and return to the OS when the child exits. fetch.sh
# checks the pinned SHA-256 (pins.env) before extracting the static 7zzs binary and License.txt.
FROM --platform=$BUILDPLATFORM alpine:3.24 AS sevenzip
ARG TARGETARCH
COPY distribution/7zip/pins.env distribution/7zip/fetch.sh distribution/7zip/LGPL-2.1.txt /src/
RUN apk add --no-cache curl xz \
    && case "$TARGETARCH" in \
         amd64) rid=linux-x64 ;; \
         arm64) rid=linux-arm64 ;; \
         *) echo "unknown TARGETARCH: $TARGETARCH" >&2; exit 1 ;; \
       esac \
    && mkdir /out \
    && sh /src/fetch.sh "$rid" /out/7zip

# ---- Headless browser ----
# MangaFire's vrf request signature and TopManhua's image CDN only answer a real browser. Maki drives
# Chrome Headless Shell over the DevTools protocol from its own process, so all the image needs is the
# browser and its libraries. amd64 gets the Chrome for Testing build; Chrome for Testing has no Linux
# arm64 build, so arm64 gets Playwright's build of the same Chromium. It lands where
# BrowserInstaller looks (PLAYWRIGHT_BROWSERS_PATH below, the folder named by revision, the
# INSTALLATION_COMPLETE marker), so the app finds it and never downloads one. Nothing here depends on
# the app's source, so the stage stays cached until these pins move; keep them in step with
# BrowserInstaller.Version, BrowserInstaller.Revision and the checksums in BrowserInstaller.Build
# (BrowserInstallerTests checks). Only the en-US locale pack is kept, since LANG is unset and
# Chromium never loads another.
FROM --platform=$BUILDPLATFORM alpine:3.24 AS browser
ARG TARGETARCH
ARG BROWSER_VERSION=149.0.7827.55
ARG BROWSER_REVISION=1228
ARG BROWSER_SHA256_AMD64=410c9407d5de3fea80d9398666be06f2aa09154a3fa7b327dc254e336bb4c4b7
ARG BROWSER_SHA256_ARM64=1652929a70f4afb17aca36fce073fb7ed22262d16825be761b0801972f43ac4f
RUN apk add --no-cache curl unzip \
    && case "$TARGETARCH" in \
         amd64) url="https://cdn.playwright.dev/builds/cft/$BROWSER_VERSION/linux64/chrome-headless-shell-linux64.zip" \
                exe=chrome-headless-shell-linux64/chrome-headless-shell sha="$BROWSER_SHA256_AMD64" ;; \
         arm64) url="https://cdn.playwright.dev/dbazure/download/playwright/builds/chromium/$BROWSER_REVISION/chromium-headless-shell-linux-arm64.zip" \
                exe=chrome-linux/headless_shell sha="$BROWSER_SHA256_ARM64" ;; \
         *) echo "unknown TARGETARCH: $TARGETARCH" >&2; exit 1 ;; \
       esac \
    && dir=/ms-playwright/chromium_headless_shell-$BROWSER_REVISION \
    && mkdir -p "$dir" \
    && curl -fsSL --retry 3 -o /tmp/shell.zip "$url" \
    && echo "$sha  /tmp/shell.zip" | sha256sum -c - \
    && unzip -q /tmp/shell.zip -d "$dir" \
    && rm /tmp/shell.zip \
    && find "$dir" -path '*/locales/*.pak' ! -name 'en-US.pak' -delete \
    && chmod -R a+rX /ms-playwright \
    && chmod a+rx "$dir/$exe" \
    && touch "$dir/INSTALLATION_COMPLETE"

# ---- Runtime ----
FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG TARGETARCH

# tini runs as PID 1, reaps orphans and forwards signals to the entrypoint. A browser Maki starts
# itself left no zombies with dotnet as PID 1, but one started by a `docker exec` command (a
# --selftest, a troubleshooting tool) left two per launch (measured 2026-11-19): its helpers
# outlive their parent and fall to PID 1, which did not reap them.
# ocl-icd-libopencl1 is the OpenCL loader (libOpenCL.so.1). OpenVINO's GPU plugin links it, so the
# amd64 image, the only one with OpenVINO, needs it. The Intel driver it loads is not in the image:
# Maki downloads that on first GPU use.
# libjemalloc2 replaces glibc malloc for Maki on amd64 (preloaded in entrypoint.sh, leaving
# build steps, health checks and Chromium untouched). Ubuntu 24.04 builds its arm64 package with
# --with-lg-page=16 (64 KiB), so it loads on 4 KiB, 16 KiB (Raspberry Pi 5) and 64 KiB kernels;
# arm64 defaults to glibc until measured (opt in with -e MAKI_ALLOCATOR=jemalloc).
RUN opencl="" \
    && if [ "$TARGETARCH" = "amd64" ]; then opencl=ocl-icd-libopencl1; fi \
    && apt-get update \
    && apt-get install -y --no-install-recommends gosu curl tini libjemalloc2 $opencl \
    && rm -rf /var/lib/apt/lists/* \
    && set -- /usr/lib/*-linux-gnu/libjemalloc.so.2 \
    && if [ ! -f "$1" ]; then echo "libjemalloc.so.2 is missing" >&2; exit 1; fi \
    && LD_PRELOAD="$1" MALLOC_CONF=narenas:2,dirty_decay_ms:50,muzzy_decay_ms:0,tcache_max:1024 /bin/true

WORKDIR /app
# The headless browser's shared libraries and fonts, the set Playwright's `install --with-deps`
# used to apt-install (less xvfb, which only a headed browser uses). Before any app file, so a code
# change never reruns it. PLAYWRIGHT_BROWSERS_PATH is a shared, world-readable path so the app (run
# via gosu as PUID) finds the browser; the name is Playwright's, kept so the folder layout an older
# image wrote still reads the same.
COPY distribution/native/install-browser-deps.sh /tmp/install-browser-deps.sh
RUN sh /tmp/install-browser-deps.sh \
    && rm -rf /var/lib/apt/lists/* /tmp/install-browser-deps.sh
ENV PLAYWRIGHT_BROWSERS_PATH=/ms-playwright
COPY --from=browser /ms-playwright /ms-playwright
# Every shared library the shell links has to resolve, or the image builds and the browser never starts.
RUN exe=$(find /ms-playwright -type f \( -name chrome-headless-shell -o -name headless_shell \)) \
    && if ldd "$exe" | grep "not found"; then exit 1; fi

# Before the app, so a code change keeps these layers. Nothing on arm64 for OpenVINO, where /out is empty.
COPY --from=openvino /out/ ./
COPY --from=sevenzip /out/ ./
RUN test -x 7zip/7zzs && test -f 7zip/License.txt && test -f 7zip/LGPL-2.1.txt
# On amd64 the folder has to be there and every library each OpenVINO file links has to resolve,
# libOpenCL.so.1 for the GPU plugin included.
RUN if [ "$TARGETARCH" = "amd64" ]; then \
      set -- openvino/libopenvino_c.so.*; \
      if [ ! -f "$1" ]; then echo "OpenVINO's C library is missing from /app/openvino" >&2; exit 1; fi; \
      for lib in openvino/*.so*; do \
        if ! out=$(ldd "$lib" 2>&1); then echo "ldd failed on $lib: $out" >&2; exit 1; fi; \
        if printf '%s\n' "$out" | grep "not found"; then echo "$lib links a library that is missing" >&2; exit 1; fi; \
      done; \
    fi

COPY distribution/docker/entrypoint.sh /entrypoint.sh
RUN chmod +x /entrypoint.sh
COPY --from=backend /app/publish ./
# Flat beside Maki.Api.dll, where JpegXl looks; the libraries find each other through an $ORIGIN rpath.
COPY --from=libjxl /out/ ./
COPY THIRD_PARTY_NOTICES.md ./
COPY --from=frontend /src/frontend/dist ./wwwroot/

# The runtime maps JIT-generated code twice, so a page is never both writable and executable: the
# executable view is what runs, a separate writable view is what the JIT writes through. It is
# defence in depth against an attacker who can already write to memory in this process turning that
# into running their own code. Both views count toward RSS, and on a NAS that is 77 MB (measured
# inside the container: RssShmem went from 77 MB to zero with this set) held for a mitigation
# against an attack that starts from an arbitrary-write primitive Maki does not hand anyone.
#
# Worth 77 MB on hardware where 8 GB is common, which is most of what runs this. A machine with RAM
# to spare should make the opposite call: -e DOTNET_EnableWriteXorExecute=1 takes the hardening back.
ENV DOTNET_EnableWriteXorExecute=0

# entrypoint.sh preloads libjemalloc.so.2 on x86_64 for Maki and its .NET child processes
# (--upscale-probe, --upscale-gpu-worker) with:
#   MALLOC_CONF=narenas:2,dirty_decay_ms:50,muzzy_decay_ms:0,tcache_max:1024
# Entrypoint helpers, HEALTHCHECK and Chromium (HeadlessBrowserLauncher strips LD_PRELOAD) stay on
# their own allocators; ad-hoc `docker exec` commands bypass entrypoint.sh and use system glibc.
# Previously the image capped glibc to MALLOC_ARENA_MAX=2 and fixed MALLOC_MMAP_THRESHOLD_=131072
# and MALLOC_TRIM_THRESHOLD_=131072, which stopped multi-core arena growth and 100-165 MB of
# retained ONNX/libvips buffers, but left 11 to 24+ MB in fragmented glibc arenas after idle
# unloads and forced every >=128 KB allocation through mmap/munmap (6.5% kernel CPU and 4.87M
# minor page faults on 10-worker ONNX upscaling). Paired cgroup v2 runs (WSL2 Ubuntu 24.04 x64):
# jemalloc cuts 10-worker ONNX upscale kernel CPU 7.2x (0.9% vs 6.5%), page faults 8.9x (548k vs
# 4.87M), wall time 4.3% (8.01 s vs 8.37 s), concurrent libvips/libjxl wall time 3.2% and page
# faults 20%, OpenVINO CPU kernel CPU 3.3x and first pass 15%, and Discover+search burst 6.4%,
# while NativeHeap.Trim() purges dirty/muzzy pages via mallctl to <50 KiB. Trade-off: jemalloc's
# ~8 MB metadata and idle thread tcaches add ~4 to 11 MiB over glibc on a fresh single-visit idle.
# Pass -e MAKI_ALLOCATOR=glibc to restore the old glibc settings on x86_64, -e MAKI_ALLOCATOR=jemalloc
# to opt in on arm64 (unmeasured on 4 KiB arm64 kernels), or -e MALLOC_CONF=... to override tuning.

# The runtime loads its LTTng tracing provider in every process, which maps liblttng-ust and starts
# two idle dotnet-ust threads (about 1 MB). Nothing in this image uses LTTng; EventPipe tools
# (dotnet-trace, dotnet-counters, dotnet-gcdump) still work without it.
ENV DOTNET_LTTng=0

ENV MAKI_CONFIG_DIR=/config
ENV MAKI_RUNTIME=docker
VOLUME /config
EXPOSE 8990

# The port is configurable in config.json, so read it from there and fall back to the default.
HEALTHCHECK --interval=60s --timeout=10s --start-period=30s \
    CMD p=$(grep -ioE '"port"[[:space:]]*:[[:space:]]*[0-9]+' /config/config.json 2>/dev/null | grep -oE '[0-9]+$'); \
        curl --noproxy '*' -f "http://localhost:${p:-8990}/initialize.json" || exit 1

# Last, so a new version only changes this metadata layer; see ARG VERSION in the backend stage.
ARG VERSION
ARG SOURCE_COMMIT
LABEL org.opencontainers.image.title="Maki" \
      org.opencontainers.image.description="Manga collection manager for the *arr ecosystem" \
      org.opencontainers.image.source="https://github.com/Orbit/Maki" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.revision="${SOURCE_COMMIT}"

# With `init: true` in a compose file docker-init is PID 1 instead; TINI_SUBREAPER keeps tini
# reaping as its child and stops it warning that it is not PID 1.
ENV TINI_SUBREAPER=1
ENTRYPOINT ["/usr/bin/tini", "--", "/entrypoint.sh"]
