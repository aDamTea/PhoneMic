#!/bin/sh
# Builds native/PhoneMicAec.dll: WebRTC's audio processing (echo canceller AEC3) with the C bridge
# in aec_bridge.cpp. Runs on Linux (or WSL); cross-compiles for 64-bit Windows with zig.
#   needs: python3, pip install ziglang==0.17.1 meson ninja, curl, unzip
# The DLL it makes is copied next to this script; build.bat embeds it in PhoneMic.exe.
set -eu
here=$(cd "$(dirname "$0")" && pwd)
work=${WORK:-${TMPDIR:-/tmp}/phonemic-aec}
mkdir -p "$work/zig" && cd "$work"

fetch() { # url file sha256
  [ -f "$2" ] || curl -fL -o "$2" "$1"
  echo "$3  $2" | sha256sum -c -
}
fetch https://static.crates.io/crates/webrtc-audio-processing-sys/webrtc-audio-processing-sys-2.1.0.crate \
      sys.crate f8f6c2b4b20a03b165378172f0dbe23c49b2630b70091026589afbe04e79cd3e
fetch https://github.com/abseil/abseil-cpp/releases/download/20240722.0/abseil-cpp-20240722.0.tar.gz \
      abseil-cpp-20240722.0.tar.gz f50e5ac311a81382da7fa75b97310e4b9006474f9560ac46f54a9967f07d4ae3
fetch https://github.com/mesonbuild/wrapdb/releases/download/abseil-cpp_20240722.0-3/abseil-cpp_20240722.0-3_patch.zip \
      abseil-cpp_20240722.0-3_patch.zip 12dd8df1488a314c53e3751abd2750cf233b830651d168b6a9f15e7d0cf71f7b

# webrtc-audio-processing 2.1 (PulseAudio's copy of WebRTC's audio processing) ships inside the crate
rm -rf src wap && mkdir src && tar -xzf sys.crate -C src
cp -r src/webrtc-audio-processing-sys-2.1.0/webrtc-audio-processing wap
mkdir -p wap/subprojects/packagecache
cp abseil-cpp-20240722.0.tar.gz abseil-cpp_20240722.0-3_patch.zip wap/subprojects/packagecache/

for tool in cc c++ ar ranlib; do
  case $tool in cc|c++) target="-target x86_64-windows-gnu" ;; *) target="" ;; esac
  printf '#!/bin/sh\nexec python3 -m ziglang %s %s "$@"\n' "$tool" "$target" > "zig/z$tool"
  chmod +x "zig/z$tool"
done
cat > win.ini <<INI
[binaries]
c = '$work/zig/zcc'
cpp = '$work/zig/zc++'
ar = '$work/zig/zar'
ranlib = '$work/zig/zranlib'
strip = 'strip'

[host_machine]
system = 'windows'
cpu_family = 'x86_64'
cpu = 'x86_64'
endian = 'little'
INI

# Windows 10 headers are needed by abseil's time zone code (windows.globalization.h)
defines="-D_WIN32_WINNT=0x0A00 -DNTDDI_VERSION=0x0A000000"
rm -rf build
meson setup build wap --cross-file=win.ini -Dbuildtype=release -Ddefault_library=static -Db_ndebug=true \
      "-Dc_args=$defines" "-Dcpp_args=$defines"
ninja -C build

libs=$(find build -name '*.a' | sort)
python3 -m ziglang c++ -target x86_64-windows-gnu -O2 -shared -std=c++17 $defines \
  -DWEBRTC_WIN -D_WIN32 -DNOMINMAX -D_USE_MATH_DEFINES -DNDEBUG -DWEBRTC_APM_DEBUG_DUMP=0 \
  -Iwap/webrtc -Iwap/subprojects/abseil-cpp-20240722.0 \
  "$here/aec_bridge.cpp" -o "$here/PhoneMicAec.dll" \
  -Wl,--start-group $libs -Wl,--end-group -lwinmm -s
echo "built $here/PhoneMicAec.dll"
sha256sum "$here/PhoneMicAec.dll"
