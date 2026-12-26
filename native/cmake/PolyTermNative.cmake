# Warnings and hardening flags for PolyTerm's own native code (issue #769), used by both shims. Include
# it after project(), then call polyterm_native_target() on each target. It doesn't change how FreeRDP
# and the other libraries are built.
#
# Every flag that depends on the compiler, linker or processor is checked first, so an older or
# different toolchain builds without it. The names are standard ones: see OpenSSF's compiler options
# hardening guide for GCC and Clang, and Microsoft's compiler and linker references for MSVC.
#
# Options:
#   CMAKE_COMPILE_WARNING_AS_ERROR=ON   (CMake's own, 3.24 or later) for CI only: other compilers warn
#                                       about other things, and that shouldn't stop anyone building.
#   POLYTERM_SANITIZE=address,undefined a test build with those sanitizers, for GCC and Clang.

include(CheckCCompilerFlag)
include(CheckCSourceCompiles)

set(POLYTERM_SANITIZE "" CACHE STRING "Sanitizers to build with, for tests only: a -fsanitize= list")

# Without a build type, GCC and Clang don't optimise, and _FORTIFY_SOURCE then does nothing. Visual
# Studio picks the configuration when it builds instead (cmake --build --config).
get_property(_polyterm_multi_config GLOBAL PROPERTY GENERATOR_IS_MULTI_CONFIG)
if(NOT _polyterm_multi_config AND NOT CMAKE_BUILD_TYPE)
    message(STATUS "No build type given: using Release")
    set(CMAKE_BUILD_TYPE Release CACHE STRING "Build type" FORCE)
endif()

function(_polyterm_add_compile_options target)
    foreach(flag IN LISTS ARGN)
        string(MAKE_C_IDENTIFIER "POLYTERM_HAS${flag}" supported)
        check_c_compiler_flag("${flag}" ${supported})
        if(${supported})
            target_compile_options(${target} PRIVATE "${flag}")
        endif()
    endforeach()
endfunction()

function(_polyterm_add_link_options target)
    foreach(flag IN LISTS ARGN)
        string(MAKE_C_IDENTIFIER "POLYTERM_LINKS${flag}" supported)
        # check_linker_flag() does the same, but needs CMake 3.18.
        set(CMAKE_REQUIRED_LINK_OPTIONS "${flag}")
        check_c_source_compiles("int main(void) { return 0; }" ${supported}
            FAIL_REGEX "[Uu]nknown|[Uu]nrecognized|ignored|LNK4044")
        if(${supported})
            target_link_options(${target} PRIVATE "${flag}")
        endif()
    endforeach()
endfunction()

function(polyterm_native_target target)
    if(MSVC)
        # /GS (stack protection), ASLR and DEP are on by default. /sdl makes /GS cover more functions,
        # and some security warnings errors.
        target_compile_options(${target} PRIVATE /W4 /sdl)
        # Control Flow Guard: indirect calls can only go to the start of a function.
        target_compile_options(${target} PRIVATE /guard:cf)
        target_link_options(${target} PRIVATE /guard:cf)
        # Allows shadow stacks (CET), which .NET turns on for the app: return addresses are checked.
        # x64 only, so it's checked for.
        _polyterm_add_link_options(${target} /CETCOMPAT)
        return()
    endif()

    _polyterm_add_compile_options(${target}
        -Wall
        -Wextra
        -Wformat=2
        -Wconversion
        -Wshadow
        -Wstrict-prototypes
        -Wmissing-prototypes
    )

    if(POLYTERM_SANITIZE)
        # Not with the flags below: _FORTIFY_SOURCE hides errors from AddressSanitizer. Without
        # -fno-sanitize-recover, UndefinedBehaviorSanitizer only prints what it finds and carries on.
        target_compile_options(${target} PRIVATE "-fsanitize=${POLYTERM_SANITIZE}"
            -fno-sanitize-recover=all -fno-omit-frame-pointer -g -U_FORTIFY_SOURCE)
        target_link_options(${target} PRIVATE "-fsanitize=${POLYTERM_SANITIZE}")
        return()
    endif()

    _polyterm_add_compile_options(${target}
        -fstack-protector-strong
        -ftrivial-auto-var-init=zero
    )
    # Checked versions of memcpy, snprintf and so on. It needs optimisation, which Debug doesn't have,
    # and an older C library takes 3 as 2. Undefined first because some distributions set their own.
    target_compile_options(${target} PRIVATE
        "$<$<NOT:$<CONFIG:Debug>>:-U_FORTIFY_SOURCE;-D_FORTIFY_SOURCE=3>")

    # macOS has no equivalent of these for an ordinary app: it doesn't support CET, pointer
    # authentication is only for Apple's own arm64e programs, its linker always makes the stack
    # non-executable, and Apple clang ignores -fstack-clash-protection.
    if(NOT APPLE)
        # Touches every page of a large stack allocation, so that it can't jump the guard page.
        _polyterm_add_compile_options(${target} -fstack-clash-protection)
        # Control flow protection. Each flag only exists on its own processor: x86, then arm64.
        _polyterm_add_compile_options(${target}
            -fcf-protection=full
            -mbranch-protection=standard
        )
        # relro and now: the table of library function addresses is filled in at load, then read-only.
        _polyterm_add_link_options(${target}
            -Wl,-z,relro
            -Wl,-z,now
            -Wl,-z,noexecstack
        )
    endif()
endfunction()
