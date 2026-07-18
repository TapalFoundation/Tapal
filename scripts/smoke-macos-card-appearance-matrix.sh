#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
app_path="${1:-$root/artifacts/alpha/osx-arm64/Tapal.app}"
if [[ "$app_path" != /* ]]; then
  app_path="$root/$app_path"
fi

matrix_size="${TAPAL_CARD_APPEARANCE_MATRIX_SIZE:-1180x760}"
matrix_tmp_root="${TAPAL_CARD_APPEARANCE_MATRIX_TMPDIR:-/private/tmp}"
output_dir="${TAPAL_CARD_APPEARANCE_MATRIX_OUTPUT_DIR:-}"
if [[ -z "$output_dir" ]]; then
  output_dir="$(mktemp -d "$matrix_tmp_root/tapal-card-appearance-matrix.XXXXXX")"
fi

if [[ ! -d "$app_path" ]]; then
  echo "Tapal.app not found: $app_path" >&2
  exit 2
fi

if [[ ! "$matrix_size" =~ ^[0-9]+x[0-9]+$ ]]; then
  echo "Invalid TAPAL_CARD_APPEARANCE_MATRIX_SIZE '$matrix_size'. Use WIDTHxHEIGHT." >&2
  exit 2
fi

mkdir -p "$output_dir"
if find "$output_dir" -maxdepth 1 -type f -name 'tapal-state-*.png' -print -quit | grep -q .; then
  echo "Card appearance matrix output directory already contains captures: $output_dir" >&2
  exit 2
fi

manifest_path="$output_dir/card-appearance-matrix.tsv"
printf 'variant\ttheme\tdensity\treduced_motion\thigh_contrast\tscope\twindow_size\n' > "$manifest_path"

themes=(Light Dark)
densities=(Comfortable Compact "High Density")
reduced_motion_values=(0 1)
high_contrast_values=(0 1)
variant_count=0

for theme in "${themes[@]}"; do
  theme_slug="$(printf '%s' "$theme" | tr '[:upper:] ' '[:lower:]-')"
  for density in "${densities[@]}"; do
    density_slug="$(printf '%s' "$density" | tr '[:upper:] ' '[:lower:]-')"
    for reduced_motion in "${reduced_motion_values[@]}"; do
      motion_slug="standard"
      if [[ "$reduced_motion" == "1" ]]; then
        motion_slug="reduced"
      fi
      for high_contrast in "${high_contrast_values[@]}"; do
        contrast_slug="normal-contrast"
        if [[ "$high_contrast" == "1" ]]; then
          contrast_slug="high-contrast"
        fi

        variant="$theme_slug-$density_slug-$motion_slug-$contrast_slug"
        printf '%s\t%s\t%s\t%s\t%s\tcard-core\t%s\n' \
          "$variant" "$theme" "$density" "$reduced_motion" "$high_contrast" "$matrix_size" \
          >> "$manifest_path"

        TAPAL_STATE_VISUAL_SMOKE_OUTPUT_DIR="$output_dir" \
        TAPAL_STATE_VISUAL_SMOKE_SIZE="$matrix_size" \
        TAPAL_STATE_VISUAL_SMOKE_THEME_MODE="$theme" \
        TAPAL_STATE_VISUAL_SMOKE_DENSITY="$density" \
        TAPAL_STATE_VISUAL_SMOKE_REDUCED_MOTION="$reduced_motion" \
        TAPAL_STATE_VISUAL_SMOKE_HIGH_CONTRAST="$high_contrast" \
        TAPAL_STATE_VISUAL_SMOKE_SCOPE="card-core" \
        TAPAL_STATE_VISUAL_SMOKE_VARIANT="$variant" \
          bash "$root/scripts/smoke-macos-packaged-state-visual.sh" "$app_path"

        variant_count=$((variant_count + 1))
      done
    done
  done
done

capture_count="$(find "$output_dir" -maxdepth 1 -type f -name 'tapal-state-*.png' | wc -l | tr -d ' ')"
expected_capture_count=$((variant_count * 10))
if [[ "$capture_count" -ne "$expected_capture_count" ]]; then
  echo "Card appearance matrix captured $capture_count files; expected $expected_capture_count." >&2
  exit 1
fi

echo "Tapal packaged card appearance matrix passed variants=$variant_count captures=$capture_count size=$matrix_size output=$output_dir"
