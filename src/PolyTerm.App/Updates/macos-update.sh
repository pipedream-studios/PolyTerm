# Installs an update once PolyTerm has closed, then starts PolyTerm again (issue #692). MacUpdateInstaller runs this
# with sh -c and these arguments:
#   1 target    the PolyTerm.app or portable folder to replace
#   2 work      a folder beside it, with the new version (new) and meanwhile the old one (old)
#   3 download  the download's folder, which is deleted
#   4 pid       the PolyTerm to wait for
target=$1 work=$2 download=$3 pid=$4

# The system's own tools, whatever else the user has installed.
PATH=/usr/bin:/bin:/usr/sbin:/sbin
export PATH
cd /
# Closing the terminal that PolyTerm was started from doesn't stop this.
trap '' HUP

# PolyTerm closes when it reads this, so nothing may be written after it.
echo ready
exec > /dev/null 2>&1

tries=0
while kill -0 "$pid"; do
  tries=$((tries + 1))
  if [ $tries -gt 600 ]; then
    # It's still open, so leave it as it is.
    rm -rf "$work" "$download"
    exit 1
  fi
  sleep 0.2
done

failure=--update-failed=failed # FailedUpdate has the words for it.
if mv "$target" "$work/old"; then
  if [ ! -e "$target" ] && mv "$work/new" "$target"; then
    failure=
  else
    mv "$work/old" "$target"
  fi
fi
# If the old version couldn't be put back either, both are left, so there's still a PolyTerm on the computer.
if [ -e "$target" ]; then rm -rf "$work"; fi
rm -rf "$download"

if [ -d "$target/Contents/MacOS" ]; then
  open -n "$target" ${failure:+--args "$failure"}
else
  cd ~ || cd /
  "$target/PolyTerm" ${failure:+"$failure"} < /dev/null &
fi
