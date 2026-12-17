#!/usr/bin/env bash
# run_test.sh <name> <expected capture count> [ENV=VALUE ...]
# Launches the game with the given env, waits for the burst capture <name>_{count-1}.png, then stops the game.
OUT=${TEMPORAL_TEST_OUT:-$HOME/vulkan-test-runs}
name=$1; count=$2; shift 2
out=$OUT/$name
mkdir -p $OUT
rm -f ${out}_*.png ${out}.png
if pgrep Interim >/dev/null; then echo "game already running"; exit 1; fi
SAVE=$(ls -d ~/.config/SpaceEngineers/Saves/76561198073087435/*/ | head -1)
before=$(md5sum "$SAVE/Sandbox.sbc" | cut -d' ' -f1)
last=$(( count - 1 ))
if [ "$count" -le 1 ]; then target="${out}.png"; else target="${out}_${last}.png"; fi
cd ~/.local/share/PulsarRelease
env VULKAN_AUTOLOAD=5 VULKAN_SCREENSHOT=${out}.png VULKAN_SCREENSHOT_COUNT=$count "$@" ./Interim.bin -sources > $OUT/$name.console 2>&1 &
start=$(date +%s)
while true; do
  sleep 3
  if grep -q "Frame captured to $target" $OUT/$name.console 2>/dev/null; then break; fi
  if ! pgrep Interim >/dev/null; then echo "game exited early"; break; fi
  if [ $(( $(date +%s) - start )) -gt ${RUN_TIMEOUT:-300} ]; then echo "timeout"; break; fi
done
sleep 2
kill -TERM $(pgrep Interim) 2>/dev/null
sleep 4
pgrep Interim >/dev/null && kill -KILL $(pgrep Interim) 2>/dev/null
after=$(md5sum "$SAVE/Sandbox.sbc" | cut -d' ' -f1)
[ "$before" != "$after" ] && echo "WARNING: save changed!"
echo "run $name done in $(( $(date +%s) - start )) s"
grep -E "\[Vulkan\].*(rror|ault|lost|Lost|FSR|fsr|Test pan|saving disabled|Upscal)" $OUT/$name.console | grep -v "^$" | head -20
grep -E "FSR3" $OUT/$name.console | head -5
