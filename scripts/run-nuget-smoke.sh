#!/usr/bin/env bash
set -euo pipefail

version="${1:?Usage: run-nuget-smoke.sh <package-version> <nupkg-directory> [runtime-identifier]}"
feed_dir="${2:?Usage: run-nuget-smoke.sh <package-version> <nupkg-directory> [runtime-identifier]}"
rid="${3:-}"
version="${version#v}"

to_dotnet_path() {
  local dir="$1"
  if command -v cygpath >/dev/null 2>&1; then
    cygpath -m "$dir"
    return
  fi
  # Git Bash pwd (/c/foo) is misread by NuGet as C:\c\foo on Windows.
  if [[ "$dir" =~ ^/([a-zA-Z])/(.*)$ ]]; then
    printf '%s:/%s' "$(printf '%s' "${BASH_REMATCH[1]}" | tr '[:lower:]' '[:upper:]')" "${BASH_REMATCH[2]}"
    return
  fi
  printf '%s' "$dir"
}

root_unix="$(cd "$(dirname "$0")/.." && pwd)"
feed_dir_unix="$(cd "$feed_dir" && pwd)"
root="$(to_dotnet_path "$root_unix")"
feed_dir="$(to_dotnet_path "$feed_dir_unix")"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

if [[ ! -f "$feed_dir_unix/MiniPty.${version}.nupkg" ]]; then
  echo "MiniPty.${version}.nupkg not found in $feed_dir_unix" >&2
  ls -la "$feed_dir_unix" >&2 || true
  exit 1
fi

cat > "$tmp/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="minipty-local" value="$feed_dir" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
EOF

# On Windows the consumer also references the out-of-band ConPTY package at the version MiniPty is verified against, so
# the smoke exercises the packed buildTransitive targets that stage OpenConsole.exe beside conpty.dll, in the portable
# layout (dotnet run) and the runtime-specific one (publish). NuGetSmoke.cs requires the host to be there on Windows.
conpty_reference=""
if [[ -n "${WINDIR:-}" || "$OSTYPE" == msys* || "$OSTYPE" == cygwin* ]]; then
  conpty_version="$(sed -n 's/.*Include="Microsoft.Windows.Console.ConPTY" Version="\([^"]*\)".*/\1/p' "$root_unix/Directory.Packages.props")"
  if [[ -z "$conpty_version" ]]; then
    echo "Microsoft.Windows.Console.ConPTY version not found in Directory.Packages.props" >&2
    exit 1
  fi
  conpty_reference="<PackageReference Include=\"Microsoft.Windows.Console.ConPTY\" Version=\"$conpty_version\" />"
fi

cat > "$tmp/NuGetSmoke.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="MiniPty" Version="$version" />
    <PackageReference Include="MiniPty.Capture" Version="$version" />
    $conpty_reference
  </ItemGroup>
  <ItemGroup>
    <Compile Include="$root/samples/SingleFiles/NuGetSmoke.cs" Link="NuGetSmoke.cs" />
  </ItemGroup>
</Project>
EOF

dotnet run --project "$tmp/NuGetSmoke.csproj" -c Release --configfile "$tmp/nuget.config"

if [[ -n "$rid" ]]; then
  out="$tmp/aot-publish"
  dotnet publish "$tmp/NuGetSmoke.csproj" -c Release -r "$rid" \
    --self-contained true -p:PublishAot=true -p:StripSymbols=true -p:DebugType=None \
    -o "$out" --configfile "$tmp/nuget.config"
  exe="$out/NuGetSmoke"
  if [[ "$rid" == win-* ]]; then
    exe="$out/NuGetSmoke.exe"
  fi
  test -f "$exe"
  if [[ "$rid" == linux-* ]]; then
    test ! -f "$out/libminipty_unix.so"
    test ! -f "$out/libminipty_unix.a"
  fi
  if [[ "$rid" == osx-* ]]; then
    test ! -f "$out/libminipty_unix.dylib"
    test ! -f "$out/libminipty_unix.a"
    test -f "$out/minipty_spawn_helper"
  fi
  "$exe"

  # The two single-file shapes that bundle minipty_spawn_helper. The .NET host extracts it without execute permission,
  # which MiniPty must restore. The first run only extracts, into a fresh directory, to check that premise: if .NET
  # starts to keep the permission, the second run no longer tests the repair. The static archive is for the NativeAOT
  # link only, so it must not reach the bundle, nor cause the warning that the bundler left it out (NETSDK1236).
  if [[ "$rid" == osx-* ]]; then
    for shape in IncludeNativeLibrariesForSelfExtract IncludeAllContentForSelfExtract; do
      out="$tmp/single-file-$shape"
      dotnet publish "$tmp/NuGetSmoke.csproj" -c Release -r "$rid" \
        --self-contained true -p:PublishSingleFile=true "-p:$shape=true" -warnaserror:NETSDK1236 \
        -o "$out" --configfile "$tmp/nuget.config"
      test ! -f "$out/minipty_spawn_helper"
      extract="$tmp/extract-$shape"
      DOTNET_BUNDLE_EXTRACT_BASE_DIR="$extract" "$out/NuGetSmoke" --extract-only
      helper="$(find "$extract" -name minipty_spawn_helper)"
      if [[ ! -f "$helper" ]]; then
        echo "$shape did not extract one minipty_spawn_helper: '$helper'" >&2
        exit 1
      fi
      if [[ -n "$(find "$out" "$extract" -name libminipty_unix.a)" ]]; then
        echo "$shape published libminipty_unix.a, which only the NativeAOT link needs" >&2
        exit 1
      fi
      if [[ -x "$helper" ]]; then
        echo "$shape extracted minipty_spawn_helper with execute permission, so this check no longer covers the repair" >&2
        exit 1
      fi
      DOTNET_BUNDLE_EXTRACT_BASE_DIR="$extract" "$out/NuGetSmoke"
      test -x "$helper"
    done
  fi
fi
