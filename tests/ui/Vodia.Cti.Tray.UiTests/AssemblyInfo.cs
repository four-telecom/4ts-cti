// Windows are created on several STA threads; WinForms/GDI+ objects shared between windows (images, fonts)
// must not be used from two threads at once, and parallel windows popping up disturb the desktop.
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]
