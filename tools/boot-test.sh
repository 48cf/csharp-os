#!/bin/sh
# Boots an ISO in QEMU without a display, and waits until the serial output has a line, or a
# timeout passes. Prints the serial output; fails if the line never came. QEMU, if set, is the
# QEMU to run (qemu-system-x86_64, or qemu-system-aarch64 or -riscv64, which boot the image from a virtio
# disk); QEMUFLAGS, if set, replaces the machine's flags (-M q35 -m 256M).
#
#   tools/boot-test.sh ISO LINE [TIMEOUT_SECONDS]

set -u
iso=$1
expected=$2
timeout=${3:-30}
log=$(mktemp)
trap 'rm -f "$log"' EXIT

qemu=${QEMU:-qemu-system-x86_64}
case "$qemu" in
*aarch64*|*riscv64*)
    accel=""
    boot="-drive file=$iso,if=none,id=boot,format=raw,readonly=on -device virtio-blk-pci,drive=boot,bootindex=0"
    ;;
*)
    accel=""
    [ -w /dev/kvm ] && accel="-enable-kvm -cpu host"
    boot="-cdrom $iso -boot d"
    ;;
esac

# shellcheck disable=SC2086
"$qemu" ${QEMUFLAGS:--M q35 -m 256M} $accel $boot -display none -serial "file:$log" -no-reboot &
qemu=$!

status=1
elapsed=0
while [ "$elapsed" -lt $((timeout * 10)) ]; do
    if grep -qF "$expected" "$log"; then
        status=0
        break
    fi
    kill -0 "$qemu" 2>/dev/null || break   # QEMU exited (a triple fault reboots, and -no-reboot quits)
    sleep 0.1
    elapsed=$((elapsed + 1))
done

kill "$qemu" 2>/dev/null
wait "$qemu" 2>/dev/null
tr -d '\r' < "$log"
if [ "$status" -ne 0 ]; then
    echo "boot-test: \"$expected\" didn't appear within ${timeout}s" >&2
fi
exit "$status"
