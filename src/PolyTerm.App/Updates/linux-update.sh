# Installs an update once PolyTerm has closed, then starts PolyTerm again (issue #693). LinuxUpdateInstaller runs this
# with sh -c and these arguments:
#   1 target    the folder to replace
#   2 work      a folder beside it, with the new version (new) and, for a swap, meanwhile the old one (old)
#   3 download  the download's folder, which is deleted
#   4 pid       the PolyTerm to wait for
#   5...        what to run the new version's install.sh with. None for an unpacked tarball, which is swapped
target=$1 work=$2 download=$3 pid=$4
shift 4

cd /
trap '' HUP

# PolyTerm closes when it reads this, so nothing may be written after it.
echo ready
exec < /dev/null > /dev/null 2>&1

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
if [ $# -gt 0 ]; then
  before=$(stat -c %i "$target")
  bash "$work/new/install.sh" "$@"
  # It puts the old folder back if it can't put the new one in place. Go by which one is there, not by how it ended:
  # only a link, the menu entry or an icon can go wrong after that.
  after=$(stat -c %i "$target")
  if [ -n "$before" ] && [ -n "$after" ] && [ "$before" != "$after" ]; then failure=; fi
elif mv "$target" "$work/old"; then
  if [ ! -e "$target" ] && mv "$work/new" "$target"; then
    failure=
  else
    mv "$work/old" "$target"
  fi
fi
# If the old version couldn't be put back either, everything is left, so there's still a PolyTerm on the computer.
if [ -e "$target" ]; then rm -rf "$work"; fi
rm -rf "$download"

cd ~ || cd /
# In the background, not with exec: this shell leads its session, and a program that does can end up with a serial port
# as its terminal.
"$target/PolyTerm" ${failure:+"$failure"} &
