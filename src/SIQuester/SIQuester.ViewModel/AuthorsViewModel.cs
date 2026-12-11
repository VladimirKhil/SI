using SIPackages;

namespace SIQuester.ViewModel;

public sealed class AuthorsViewModel(Authors model, InfoViewModel owner) : LinksViewModel(model, owner)
{
    public Authors Model { get; private set; } = model;

    protected override void LinkTo(int index, object arg)
    {
        var document = OwnerDocument ?? throw new InvalidOperationException("Document is undefined");
        document.Document.SetAuthorLink(this, index, document.Document.Authors.IndexOf((AuthorInfo)arg));
    }

    protected override bool CanRemove() => !(this == OwnerDocument?.Package?.Info?.Authors && Count == 1);
}
