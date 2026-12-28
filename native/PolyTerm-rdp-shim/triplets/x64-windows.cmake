# vcpkg's own x64-windows triplet (triplets/x64-windows.cmake at the commit pinned in vcpkg.json), with
# Control Flow Guard and CET turned on for the libraries that go into the Windows packages (issue #791).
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
set(VCPKG_LINKER_FLAGS "/CETCOMPAT")
set(VCPKG_C_FLAGS "")
set(VCPKG_CXX_FLAGS "")

# Not OpenSSL: Control Flow Guard ends the process when it uses Poly1305, which TLS does with the ChaCha20
# ciphers. Its assembly picks the Poly1305 functions at run time, and the linker doesn't know that they may be
# called through a pointer. Seen with OpenSSL's own tests, 3.5.10.
if(NOT PORT STREQUAL "openssl")
    string(APPEND VCPKG_C_FLAGS "/guard:cf")
    string(APPEND VCPKG_CXX_FLAGS "/guard:cf")
    string(APPEND VCPKG_LINKER_FLAGS " /guard:cf")
endif()
