#pragma once

namespace sbk
{
    // The log never takes more than about twice this: micfx.log plus the previous one, micfx.old.log.
    inline constexpr unsigned long long MaxLogBytes = 1024 * 1024;

    // Appends a line to %ProgramData%\SoundBoardKing\micfx.log. Never call from APOProcess.
    // The installer creates the folder with write access for LOCAL SERVICE; if it is missing
    // the call silently does nothing.
    void Log(const wchar_t* format, ...);
}
