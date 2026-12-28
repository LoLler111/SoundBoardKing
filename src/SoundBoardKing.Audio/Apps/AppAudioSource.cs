namespace SoundBoardKing.Audio.Apps;

/// <param name="Path">The program's file, which identifies the app from one run to the next.</param>
/// <param name="ProcessId">Its first process: the others, browser tabs included, descend from it.</param>
/// <param name="IsSounding">It is playing something right now.</param>
/// <param name="UsesMicrophone">
/// It is recording: a call. Sent into the microphone, the others would hear their own voices come back.
/// </param>
public sealed record AppAudioSource(string Path, string Name, int ProcessId, bool IsSounding, bool UsesMicrophone);
