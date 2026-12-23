namespace Base.Ui;

/// <summary>
/// The page of one document: what is known about it and the document itself. From 900 px of window the facts stand at the left (320 px or more, 480 px from 1600 px) and the document at the right, staying in view while the facts
/// scroll, as high as the window lets it above the action pill. On a phone the document stands first (at most 62 % of the window's height), then the facts. It holds any two parts; a <see cref="DocView"/> scrolls its pages
/// inside that height. <c>new DocBeside(facts, document)</c>. Works without script.
/// </summary>
public sealed class DocBeside(IComponent facts, IComponent document) : IComponent
{
    public void Write(ref Html h)
    {
        h.Use("c/DocBeside.css");
        h.Open(Tag.Div); h.Class("doc-beside"u8);
        // the document is first in the markup: a phone, a reader and the keys meet it first; the wide layout puts it in the right column
        h.Open(Tag.Div); h.Class("doc-beside-doc"u8); document.Write(ref h); h.Close(Tag.Div);
        h.Open(Tag.Div); h.Class("doc-beside-facts"u8); facts.Write(ref h); h.Close(Tag.Div);
        h.Close(Tag.Div);
    }
}
