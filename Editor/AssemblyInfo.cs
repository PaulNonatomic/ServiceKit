using System.Runtime.CompilerServices;

// Allow the EditMode test assembly to run the auto-assignment passes directly. In batch mode the editor does
// not pump EditorApplication.delayCall or raise hierarchyChanged, so tests cannot rely on those to start them.
[assembly: InternalsVisibleTo("com.nonatomic.servicekit.tests.editmode")]
