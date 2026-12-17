#!/bin/sh
# Reproduces the Roslyn DLLs next to this script (used by run_csharp when no Roslyn is loaded in the domain):
# downloads each package from nuget.org, checks the .nupkg and the extracted netstandard2.0 DLL against the
# SHA-256 pins below, and copies the DLL here.
#   ./fetch.sh          download and verify
#   ./fetch.sh --check  only verify the DLLs already here (no network)
set -eu
cd "$(dirname "$0")"

# package/version  nupkg-sha256  dll  dll-sha256
PINS='
microsoft.codeanalysis.common/4.8.0 dc81229d54d9abafda6a331503c5d344edcb4c812dd0fba11b22131892edab3e Microsoft.CodeAnalysis.dll aab3674134122f9c04fcb55a2d1af2d19342cf92a1e593159236dfbce05de59c
microsoft.codeanalysis.csharp/4.8.0 3263a75c9bddfdecece543dcab218b9db673e66f9579da517c1fa415979eaa45 Microsoft.CodeAnalysis.CSharp.dll bc4e4cfe276fb97e70978e1d484e806c5a1c9301d1f9752c6d39840840118723
system.collections.immutable/7.0.0 f5a9f6c1bc6e7b6aabb6e818112f5ac2c85083e29f26a6a386786ce3991021d9 System.Collections.Immutable.dll 1255194f6ec9c1874085cdab24495fcd1430958018350d7b6630fd04b44bcb81
system.reflection.metadata/7.0.0 1b000a4219213c1613aa645d1bd73db5aaab292283c325203848562cac5634f2 System.Reflection.Metadata.dll c03b73b3ae01363313d151ad9fb77c3dff378814bdeb12b9b435a6d50f40b833
system.memory/4.5.5 10f43da352a29fb2b3188e4edd4dcf5100194c8b526e4f61fe2e2b5623775a22 System.Memory.dll 11590d8bb3b12f29f4202b3ef8593229a5cd6debb61e76cba9ac5493a82ee382
system.runtime.compilerservices.unsafe/6.0.0 6c41b53e70e9eee298cff3a02ce5acdd15b04125589be0273f0566026720a762 System.Runtime.CompilerServices.Unsafe.dll 01748200f2400c742aa689f1f5101bd6298efdfd92c00c18f4fa473847235ba9
system.text.encoding.codepages/7.0.0 782293570ba60f4e7564472825c0d54469c8180b04bcaa5f1f7c9d2a5b87c66a System.Text.Encoding.CodePages.dll eaf68151619943ab2dc46247f2d22a29de0ea3805a56de0c32b75af12f89e74c
system.threading.tasks.extensions/4.5.4 a304a963cc0796c5179f9c6b7d8022bbce3b2fa7c029eb6196f631f7b462d678 System.Threading.Tasks.Extensions.dll 09901f63ebc4b8f0897b0128fb230c146529aee5c5cc90d7a7872e66a976bb5f
system.buffers/4.5.1 c30b3dd2c7e2f4cee4b823d692fd42118309b42ab1f5007f923d329a5b0d6b12 System.Buffers.dll c65fff603b283dc966d1a8b730c11d5e5e750e8021bd24640612f6cc3f2c6fb7
system.numerics.vectors/4.5.0 a9d49320581fda1b4f4be6212c68c01a22cdf228026099c20a8eabefcf90f9cf System.Numerics.Vectors.dll 17924e5dc87e0d6229d2dd0bcfc1fdfabd820901b13a68baa89fcb80c4d1a67f
'

sha256() {
  if command -v sha256sum >/dev/null 2>&1; then sha256sum "$1" | cut -d' ' -f1; else shasum -a 256 "$1" | cut -d' ' -f1; fi
}

verify() { # <file> <expected>
  actual=$(sha256 "$1")
  if [ "$actual" != "$2" ]; then
    echo "SHA-256 mismatch for $1: expected $2, got $actual" >&2
    exit 1
  fi
}

if [ "${1:-}" = "--check" ]; then
  echo "$PINS" | while read -r pkg nupkg_sha dll dll_sha; do
    [ -n "$pkg" ] || continue
    verify "$dll" "$dll_sha"
  done
  echo "all DLLs match their pins"
  exit 0
fi

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
echo "$PINS" | while read -r pkg nupkg_sha dll dll_sha; do
  [ -n "$pkg" ] || continue
  id=${pkg%/*}; version=${pkg#*/}
  nupkg="$tmp/$id.$version.nupkg"
  curl -sfL "https://api.nuget.org/v3-flatcontainer/$id/$version/$id.$version.nupkg" -o "$nupkg"
  verify "$nupkg" "$nupkg_sha"
  unzip -qo "$nupkg" "lib/netstandard2.0/$dll" -d "$tmp/$id"
  verify "$tmp/$id/lib/netstandard2.0/$dll" "$dll_sha"
  cp "$tmp/$id/lib/netstandard2.0/$dll" "$dll"
  echo "$dll <- $id $version"
done
echo "done"
