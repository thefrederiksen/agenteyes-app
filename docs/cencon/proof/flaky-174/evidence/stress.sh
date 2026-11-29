#!/bin/sh
# 4 copies of the port-touching classes at once, 10 rounds each: 4 processes allocating loopback ports concurrently.
for w in 1 2 3 4; do sh /ev/loop.sh 10 > /tmp/w$w.txt 2>&1 & done
wait
cat /tmp/w*.txt | grep -E "Failed!" ; cat /tmp/w*.txt | grep "LOOP RESULT"
