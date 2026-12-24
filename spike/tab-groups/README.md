# Tab groups spike (#606)

Throwaway. Renders the real main window with grouped tabs and checks selection, focus and closing.

    dotnet build spike/tab-groups/tabrender.csproj
    POLYTERM_DATA_DIR=<empty folder> dotnet spike/tab-groups/bin/Debug/net10.0/ThemeCheck.dll <output folder> dark   # or light

`SPIKE_PLAIN_MOVE=1` moves the active tab directly, which shows the lost selection. The assembly is named `ThemeCheck`
only to see the app's internals.
