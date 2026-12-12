cmake_minimum_required(VERSION 3.16)
project(sandsim_c C)

# Optimised by default (the solver is only useful optimised).
if(NOT CMAKE_BUILD_TYPE)
  set(CMAKE_BUILD_TYPE Release CACHE STRING "" FORCE)
endif()

set(CMAKE_C_STANDARD 17)
set(CMAKE_C_STANDARD_REQUIRED ON)
set(CMAKE_C_VISIBILITY_PRESET hidden)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)

option(SS_NATIVE "Tune for this CPU (-march=native)" ON)
option(SS_OPENMP "Use OpenMP threads" ON)

# Exactness: no -ffast-math, no FMA contraction. The kernels reproduce the C# float arithmetic operation by
# operation (README "Determinism"); contraction or reassociation would change the last bits.
set(SS_FLAGS -O3 -ffp-contract=off -fno-math-errno -fno-trapping-math -Wall -Wextra -Wno-unused-parameter)
if(SS_NATIVE)
  list(APPEND SS_FLAGS -march=native)
endif()

add_library(sandsim_c SHARED
  src/misc.c
  src/thermal.c
  src/loose.c
  src/gas_faces.c
  src/gas_cells.c
  src/contacts.c
  src/solve.c
  src/health.c
  src/dust.c
)
target_include_directories(sandsim_c PUBLIC include)
target_compile_options(sandsim_c PRIVATE ${SS_FLAGS})
string(REPLACE ";" " " SS_FLAGS_STR "${SS_FLAGS}")
target_compile_definitions(sandsim_c PRIVATE SS_BUILD_FLAGS="${SS_FLAGS_STR}")
target_link_libraries(sandsim_c PRIVATE m)
if(SS_OPENMP)
  find_package(OpenMP REQUIRED)
  target_link_libraries(sandsim_c PRIVATE OpenMP::OpenMP_C)
endif()

# Fast C unit tests (no .NET): ctest -L fast
enable_testing()
add_executable(test_kernels tests/test_kernels.c)
target_link_libraries(test_kernels PRIVATE sandsim_c m)
target_compile_options(test_kernels PRIVATE -O2 -Wall)
add_test(NAME c_kernels COMMAND test_kernels)
set_tests_properties(c_kernels PROPERTIES LABELS "fast")
