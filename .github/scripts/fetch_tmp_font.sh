#!/usr/bin/env bash
# 下载与插件默认配置匹配的 TMP 字体包。
# Download the TMP font bundle used by the plugin's default configuration.

set -euo pipefail

output="${1:?Usage: fetch_tmp_font.sh OUTPUT_FILE}"
url='https://github.com/InoryS/TMP_font/releases/download/v3/NotoSansSC_sdf32_optimized_12k_lz4_2020'

curl --fail --silent --show-error --location --retry 3 --connect-timeout 15 \
  --max-time 180 --output "${output}" "${url}"
