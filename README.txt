ORB FOR A WINDOWS ASSISTANT

OrbPopup.exe      The small desktop orb, ready to run
OrbPopup.cs       Its full code
OrbSettings.txt   Size, wake phrases and sensitivity
build.cmd         Rebuilds OrbPopup.exe after a code change (exit the orb first)
app.manifest      Needed by build.cmd
plasma-orb.html   The larger browser version (separate, not needed by the desktop orb)

INSTRUCTIONS FOR THE AGENT

Add the desktop orb to my Windows assistant. Keep the desktop orb's files together.
The orb is only the visual part. It doesn't understand commands or reply.

Start it hidden when the assistant starts: OrbPopup.exe --background
Show it when I call the assistant:         OrbPopup.exe --show
Hide it when the conversation ends:        OrbPopup.exe --hide
Close it when the assistant closes:        OrbPopup.exe --exit

Start it once with --background and don't wait for that process to finish.
After that, each command controls the orb that's already running.
Only one copy can run at a time. Close any older copy before starting this one.
The orb reacts to my microphone, not to the assistant's audio output.
It hides after 8 seconds of quiet. Change hide_after in OrbSettings.txt, or
send --show again during long pauses, at least every few seconds.
If my assistant already has its own wake word, set voice_wakeup = off in
OrbSettings.txt. The orb will then use the mic only while it's showing.
Exit and restart the orb after changing OrbSettings.txt.