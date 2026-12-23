# Installs an update once PolyTerm has closed, then starts PolyTerm again (issue #692). MacUpdateInstaller runs this
# with sh -c and these arguments:
#   1 step      update, or swap for the part that runs as an administrator, which this script starts itself
#   2 target    the PolyTerm.app or portable folder to replace
#   3 work      a folder beside it, for the new version (new) and meanwhile the old one (old)
#   4 staged    where the new version is when this user can't change the target's folder. Otherwise empty: it's in work
#   5 download  the download's folder, which is deleted
#   6 pid       the PolyTerm to wait for
#   7 script    this script
#   8 ask       the AppleScript that runs its arguments as an administrator
# Its first line of output is "ready" when it's waiting for PolyTerm to close, "declined" when the user didn't give an
# administrator's password, or "failed".
step=$1 target=$2 work=$3 staged=$4 download=$5 pid=$6 script=$7 ask=$8

# The system's own tools, whatever else the user has installed.
PATH=/usr/bin:/bin:/usr/sbin:/sbin
export PATH
cd /
# Closing the terminal that PolyTerm was started from doesn't stop this.
trap '' HUP

# Says how it went: done, failed, or open when PolyTerm never closed. Nothing has changed in the last two.
swap() {
  if [ -n "$staged" ]; then
    # Owned by whoever owns the old version, so that updating doesn't change who can alter PolyTerm.
    if ! { mkdir -m 755 "$work" && ditto --noqtn "$staged" "$work/new" &&
      chown -R "$(stat -f %u:%g "$target")" "$work/new"; }; then
      rm -rf "$work"
      echo failed
      return
    fi
  fi
  : > "$work/ready"

  tries=0
  while kill -0 "$pid" 2>/dev/null; do
    tries=$((tries + 1))
    if [ $tries -gt 600 ]; then
      rm -rf "$work"
      echo open
      return
    fi
    sleep 0.2
  done

  outcome=failed
  if mv "$target" "$work/old"; then
    if [ ! -e "$target" ] && mv "$work/new" "$target"; then
      outcome=done
    else
      mv "$work/old" "$target"
    fi
  fi
  # If the old version couldn't be put back either, both are left, so there's still a PolyTerm on the computer.
  if [ -e "$target" ]; then rm -rf "$work"; fi
  echo $outcome
}

if [ "$step" = swap ]; then
  swap
  exit
fi

if [ -n "$staged" ]; then
  osascript -e "$ask" "$script" polyterm-update swap "$target" "$work" "$staged" "$download" "$pid"
else
  swap
fi > "$download/outcome" 2> "$download/error" &
swapping=$!

while [ ! -e "$work/ready" ]; do
  if ! kill -0 $swapping 2>/dev/null; then
    # What osascript says when the user chooses Cancel.
    if grep -q -e '(-128)' "$download/error"; then echo declined; else echo failed; fi
    exit 1
  fi
  sleep 0.1
done
# PolyTerm closes when it reads this, so nothing may be written after it.
echo ready

wait $swapping
outcome=$(cat "$download/outcome")
rm -rf "$download"
case $outcome in
  open) exit 1 ;;
  done) failure= ;;
  *) failure=--update-failed=failed ;; # FailedUpdate has the words for it.
esac

if [ -d "$target/Contents/MacOS" ]; then
  open -n "$target" ${failure:+--args "$failure"}
else
  cd ~ || cd /
  "$target/PolyTerm" ${failure:+"$failure"} < /dev/null > /dev/null 2>&1 &
fi
