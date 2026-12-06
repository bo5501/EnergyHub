#!/usr/bin/env bash
# 打 Thunderstore 发布包：编译 → 图标 → 组装 → zip。
# 产物：dist/EnergyHub-<version>.zip
#
# 1.19.3 起包内插件目录只有一个 DSPEnergyHub.dll：
#   · 不再有 DSPEnergyHub.Nebula.bin（联机桥接子模块已移除，审核不接受 .bin）
#   · 不再有 .pdb
set -e

ROOT="$(cd "$(dirname "$0")" && pwd)"
PKG="$ROOT/dist/EnergyHub"
# 包名默认用原始 listing 的 EnergyHub（版主解锁后上传才能更新原条目，而不是再开一条新包）
# 要走改名方案时才用： TS_PACKAGE_NAME=EnergyHubTower ./package.sh
PKGNAME="${TS_PACKAGE_NAME:-EnergyHub}"
VERSION="$(grep -oP 'Version = "\K[0-9.]+' "$ROOT/src/EnergyHub/C.cs" | head -1)"

# 选一个装了 Pillow 的解释器（图标生成与校验都要用 PIL）
pick_py() {
  for p in "${PYTHON:-}" "$(command -v python)" "$(command -v python3)" \
           /d/Python/Python312/python /c/Python312/python; do
    [ -n "$p" ] || continue
    if "$p" -c "import PIL" >/dev/null 2>&1; then echo "$p"; return; fi
  done
  echo python
}
PY="$(pick_py)"
echo "== Python: $PY"

echo "== 版本 $VERSION / 包名 $PKGNAME"

# 1) 编译（不部署：游戏开着时 plugins 里的 dll 会被锁住，打包只需要 bin/Release）
DOTNET="/c/Program Files/dotnet/dotnet"
echo "== 编译"
"$DOTNET" build "$ROOT/src/EnergyHub/EnergyHub.csproj" -c Release --nologo -v q

# 2) 清空包目录（放到生成图标之前，避免上一版残留的 .bin/.pdb 被打进 zip；图标会重新生成）
echo "== 清空 $PKG"
rm -rf "$PKG"
# 包内路径用「EnergyHub/」，不要带 BepInEx/plugins 前缀：
# r2modman / Thunderstore 安装时会自己放到 BepInEx/plugins/<作者>-<Mod名>/ 下，
# 再套一层 BepInEx/plugins 会变成 .../BOBO550-EnergyHub/BepInEx/plugins/... 的嵌套废目录。
mkdir -p "$PKG/EnergyHub"

# 3) 图标（256x256 PNG）
"$PY" "$ROOT/tools/make_icon.py"

# 3.5) 拷 dll
cp "$ROOT/src/EnergyHub/bin/Release/DSPEnergyHub.dll" "$PKG/EnergyHub/"

# README：优先用 docs 里的玩家版，没有就用仓库 README
if [ -f "$ROOT/docs/README-thunderstore.md" ]; then
  cp "$ROOT/docs/README-thunderstore.md" "$PKG/README.md"
else
  cp "$ROOT/README.md" "$PKG/README.md"
fi

# 更新日志：Thunderstore 会在页面上渲染包内的 CHANGELOG.md
cp "$ROOT/CHANGELOG.md" "$PKG/CHANGELOG.md"

# 3.5) manifest：版本号与短描述统一由 tools/stamp_manifest.py 生成，避免每版手改漏字段
"$PY" "$ROOT/tools/stamp_manifest.py" "$PKG/manifest.json" "$VERSION"

# 4) 校验：manifest 版本 / 图标尺寸 / 插件目录只允许一个 dll
"$PY" - "$PKG" "$VERSION" "$PKGNAME" <<'PY'
import json, os, sys
from PIL import Image

pkg, ver, pkgname = sys.argv[1], sys.argv[2], sys.argv[3]
need = ["manifest.json", "icon.png", "README.md", "CHANGELOG.md",
        "EnergyHub/DSPEnergyHub.dll"]
for f in need:
    p = os.path.join(pkg, f)
    assert os.path.isfile(p), "缺文件: " + f
    print("  ok  %-46s %8d B" % (f, os.path.getsize(p)))

# 插件目录必须只有 DSPEnergyHub.dll —— 多出 .bin/.pdb/第二个 dll 会被 Thunderstore 审核打回
plug = os.path.join(pkg, "EnergyHub")
names = sorted(os.listdir(plug))
assert names == ["DSPEnergyHub.dll"], "插件目录只应有 DSPEnergyHub.dll，实际: %r" % (names,)
print("  ok  %-46s %s" % ("EnergyHub/", names[0]))

m = json.load(open(os.path.join(pkg, "manifest.json"), encoding="utf-8"))
assert m["name"] == pkgname, (m["name"], pkgname)
assert m["version_number"] == ver, (m["version_number"], ver)
assert len(m["description"]) <= 250, len(m["description"])
assert m["dependencies"], "dependencies 为空"
for d in m["dependencies"]:
    assert d.count("-") >= 2, "依赖格式不对: " + d
img = Image.open(os.path.join(pkg, "icon.png"))
assert img.size == (256, 256) and img.format == "PNG", (img.size, img.format)
print("  ok  manifest %s / icon %s / deps %d" % (m["version_number"], img.size, len(m["dependencies"])))
PY

# 5) 打包（zip 根目录直接是 manifest/icon/README/BepInEx）
OUT="$ROOT/dist/$PKGNAME-$VERSION.zip"
rm -f "$OUT"
"$PY" - "$PKG" "$OUT" <<'PY'
import os, sys, zipfile
pkg, out = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
    for root, _, files in os.walk(pkg):
        for f in sorted(files):
            full = os.path.join(root, f)
            rel = os.path.relpath(full, pkg).replace("\\", "/")
            z.write(full, rel)
print("zip:", out)
with zipfile.ZipFile(out) as z:
    for i in z.infolist():
        print("   %-52s %8d B" % (i.filename, i.file_size))
PY

echo "== 完成: $OUT"
