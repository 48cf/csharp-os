#!/bin/sh
# Boots an ISO made with acpi-dump on the kernel's command line, and takes the ACPI tables it
# writes to the serial port (in acpidump's format) out of the log with acpixtract: one .dat file
# per table, in the output directory.
#
#   tools/dump-acpi.sh ISO OUTPUT_DIRECTORY

set -eu
iso=$1
out=$2
log=$(mktemp)
trap 'rm -f "$log"' EXIT

"$(dirname "$0")/boot-test.sh" "$iso" "csos: acpi dump ends" > "$log"
mkdir -p "$out"
sed -n '/^csos: acpi dump begins$/,/^csos: acpi dump ends$/p' "$log" | grep -v '^csos: ' > "$out/acpidump.txt"
(cd "$out" && acpixtract -a acpidump.txt > /dev/null && rm acpidump.txt)
ls "$out"
