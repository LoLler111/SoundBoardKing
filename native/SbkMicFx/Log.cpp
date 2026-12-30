#include "Log.h"

#include <windows.h>
#include <shlobj.h>
#include <cstdarg>
#include <cstdio>

namespace sbk
{
    namespace
    {
        SRWLOCK g_lock = SRWLOCK_INIT;

        bool LogFolder(wchar_t (&folder)[MAX_PATH])
        {
#ifdef SBK_TEST_LOG_FOLDER
            // The test harness must not write into (or rotate) the real log.
            return ExpandEnvironmentStringsW(SBK_TEST_LOG_FOLDER, folder, MAX_PATH) != 0;
#else
            PWSTR programData = nullptr;
            if (FAILED(SHGetKnownFolderPath(FOLDERID_ProgramData, 0, nullptr, &programData)))
                return false;
            const int length = _snwprintf_s(folder, _TRUNCATE, L"%s\\SoundBoardKing", programData);
            CoTaskMemFree(programData);
            return length > 0;
#endif
        }

        // Starts a new file once the current one is full, keeping the full one as micfx.old.log.
        // When it cannot be moved (open in a program that forbids it) it just grows until the next line.
        void RotateIfFull(const wchar_t* path, const wchar_t* oldPath)
        {
            WIN32_FILE_ATTRIBUTE_DATA info{};
            if (!GetFileAttributesExW(path, GetFileExInfoStandard, &info))
                return;
            const ULONGLONG size = (static_cast<ULONGLONG>(info.nFileSizeHigh) << 32) | info.nFileSizeLow;
            if (size < MaxLogBytes)
                return;
            // Versions without a limit left files of tens of MB: not worth keeping a copy of those.
            if (size > 2 * MaxLogBytes)
                DeleteFileW(path);
            else
                MoveFileExW(path, oldPath, MOVEFILE_REPLACE_EXISTING);
        }
    }

    void Log(const wchar_t* format, ...)
    {
        wchar_t message[512];
        va_list args;
        va_start(args, format);
        _vsnwprintf_s(message, _TRUNCATE, format, args);
        va_end(args);

        wchar_t folder[MAX_PATH], path[MAX_PATH], oldPath[MAX_PATH];
        if (!LogFolder(folder) ||
            _snwprintf_s(path, _TRUNCATE, L"%s\\micfx.log", folder) < 0 ||
            _snwprintf_s(oldPath, _TRUNCATE, L"%s\\micfx.old.log", folder) < 0)
            return;

        SYSTEMTIME time;
        GetLocalTime(&time);
        wchar_t line[640];
        const int length = swprintf_s(line, L"%04u-%02u-%02u %02u:%02u:%02u [%lu] %s\r\n",
                                      time.wYear, time.wMonth, time.wDay, time.wHour, time.wMinute, time.wSecond,
                                      GetCurrentProcessId(), message);
        if (length <= 0)
            return;

        // Store as UTF-8 so the file opens cleanly in any editor.
        char utf8[1280];
        const int bytes = WideCharToMultiByte(CP_UTF8, 0, line, length, utf8, sizeof(utf8), nullptr, nullptr);
        if (bytes <= 0)
            return;

        // One thread at a time, or two could both find the file full and the second would
        // replace the copy just made with the new, nearly empty file.
        AcquireSRWLockExclusive(&g_lock);
        RotateIfFull(path, oldPath);
        HANDLE file = CreateFileW(path, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                                  OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (file != INVALID_HANDLE_VALUE)
        {
            DWORD written = 0;
            WriteFile(file, utf8, static_cast<DWORD>(bytes), &written, nullptr);
            CloseHandle(file);
        }
        ReleaseSRWLockExclusive(&g_lock);
    }
}
