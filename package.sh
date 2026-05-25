#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
VERSION="$(grep -m1 '<AssemblyVersion>' "$ROOT/AdaptiveCoverCapture.csproj" | sed -E 's/.*<AssemblyVersion>([^<]+)<.*/\1/')"
PACKAGE_DIR="$ROOT/release/AdaptiveCoverCapture-v$VERSION"
PACKAGE_ZIP="$ROOT/release/AdaptiveCoverCapture-v$VERSION.zip"

bash "$ROOT/build.sh"

rm -rf "$PACKAGE_DIR" "$PACKAGE_ZIP"
mkdir -p "$PACKAGE_DIR"

cp "$ROOT/dist/AdaptiveCoverCapture.dll" "$PACKAGE_DIR/"
cp "$ROOT/README.md" "$PACKAGE_DIR/README.md"

cat > "$PACKAGE_DIR/INSTALL.md" <<EOF
Emby 自适应封面补全 v$VERSION

安装步骤：
1. 将 AdaptiveCoverCapture.dll 复制到 Emby 插件目录。
   Docker 常见容器内路径：/config/plugins/AdaptiveCoverCapture.dll
2. 重启 Emby。
3. 进入 Emby 后台 -> 插件 -> 自适应封面补全，按需选择媒体库。
4. 进入 Emby 后台 -> 计划任务，执行「自适应补全视频封面」。

说明：
- 默认只处理 .strm 视频。
- 任务会先尝试对缺失视频截图。
- 视频截图失败时，可借用同文件夹视频、父文件夹、同系列视频或祖先文件夹封面兜底。
- 视频处理后会补文件夹封面。
EOF

(cd "$ROOT/release" && zip -qr "$(basename "$PACKAGE_ZIP")" "$(basename "$PACKAGE_DIR")")

echo "Package: $PACKAGE_ZIP"
