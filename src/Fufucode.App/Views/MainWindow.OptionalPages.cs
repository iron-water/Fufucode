using System.IO;
using Fufucode.App.Features.Library;

namespace Fufucode.App;

public partial class MainWindow
{
    private LibraryPageView CreateLibraryPage()
    {
        _libraryService ??= new LibraryService(Path.Combine(
            Program.SelfTestDataRoot ?? _options.CreateAppDataLayout().Root, "library"));
        var view = new LibraryPageView();
        var library = new LibraryViewModel(_libraryService);
        library.CitationCopyRequested += text => library.StatusText = AcceptLibraryCitation(text);
        view.Attach(library);
        return view;
    }
}
