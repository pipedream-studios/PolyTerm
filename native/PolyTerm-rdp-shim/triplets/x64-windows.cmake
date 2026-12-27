# vcpkg's own x64-windows triplet (triplets/x64-windows.cmake at the commit pinned in vcpkg.json), with
# Control Flow Guard and CET turned on for every library that goes into the Windows packages (issue #791).
# CMakeLists.txt makes vcpkg use it. When the pinned commit changes, compare the first part with vcpkg's.
#
# It keeps vcpkg's name, so it replaces the triplet of that name for this project only. A build with
# another name would put the DLLs in another folder, where nothing looks for them.
set(VCPKG_TARGET_ARCHITECTURE x64)
set(VCPKG_CRT_LINKAGE dynamic)
set(VCPKG_LIBRARY_LINKAGE dynamic)
set(VCPKG_PROVIDED_FORTRAN ON)

# The same flags as our own shim gets from native/cmake/PolyTermNative.cmake. /CETCOMPAT is a promise that a
# library's code, assembly included, never changes a return address: docs/testing.md says how that was checked.
set(VCPKG_C_FLAGS "/guard:cf")
set(VCPKG_CXX_FLAGS "/guard:cf")
set(VCPKG_LINKER_FLAGS "/guard:cf /CETCOMPAT")
