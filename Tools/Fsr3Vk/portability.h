#pragma once
#include <cstring>
#include <cwchar>
#include <cstdio>
#include <cwctype>
#include <cstddef>
#include <cmath>
using std::floor;
using std::log2;
#ifndef _countof
#define _countof(a) (sizeof(a) / sizeof((a)[0]))
#endif
#ifndef FFX_UNUSED
#define FFX_UNUSED(x) (void)(x)
#endif
inline wchar_t* wcscpy_s(wchar_t* dst, const wchar_t* src) { return wcscpy(dst, src); }
inline wchar_t* wcscpy_s(wchar_t* dst, size_t, const wchar_t* src) { return wcscpy(dst, src); }
inline char* strcpy_s(char* dst, const char* src) { return strcpy(dst, src); }
inline char* strcpy_s(char* dst, size_t, const char* src) { return strcpy(dst, src); }
#define sprintf_s snprintf
