using Base.Ui;

namespace Base.Web.Catalogue;

/// <summary>The two forms of the small parts side by side (decision 984): form A, the default, on the left and form B on the right. An app says its default once (<c>Look.Forms</c>), a part may name its own (<c>Form</c>).</summary>
internal static partial class CatalogueExamples
{
    private static IComponent Both(Func<PartForm, IComponent> make) =>
        new PanelRow((1, new Card("catalog.sf.a", make(PartForm.A))), (1, new Card("catalog.sf.b", make(PartForm.B))));

    private static IComponent FormRow(string titleKey, string subKey, IComponent end) =>
        new El(Tag.Li, new El(Tag.Div,
            new El(Tag.Div, new El(Tag.Span, new T(titleKey)).Class("rn"), new El(Tag.Span, new T(subKey)).Class("rm")).Class("g"),
            end).Class("row"));

    [Example("Actions", "Forms of the post button", "A button on a row in form A (the usual white key) and form B (a tinted key, the colour says what happens; on a phone under its row at full width).", typeof(PostButton), typeof(PartForm), typeof(PartForms), Wide = true)]
    private static IComponent PostButtonFormsExample() =>
        // show
        Both(form => new El(Tag.Ul,
            FormRow("catalog.sf.backup", "catalog.sf.paused", new PostButton(Here, "catalog.postbutton.resume") { Form = form, Tint = ButtonTint.Ok, IconName = "play" }),
            FormRow("catalog.sf.share", "catalog.sf.until", new PostButton(Here, "catalog.postbutton.take_back") { Form = form, IconName = Ic.Refresh }),
            FormRow("catalog.sf.device", "catalog.sf.last", new PostButton(Here, "catalog.postbutton.forget") { Form = form, Kind = ButtonKind.QuietDanger, IconName = Ic.Trash })).Class("list"));
        // end

    [Example("Actions", "Forms of the quiet link", "The second way under a main button: form A the white secondary key, as wide as the main button; form B a row with a tile and an arrow, the question above and the way below.", typeof(QuietLink), typeof(PartForm), Wide = true)]
    private static IComponent QuietLinkFormsExample() =>
        // show
        Both(form => new El(Tag.Div,
            new Button("catalog.sf.passkey", ButtonKind.Primary) { IconName = Ic.Key, Wide = true },
            new QuietLink("/base/catalog", "catalog.sf.code") { Form = form, IconName = Ic.Lock, QuestionKey = "catalog.sf.no_passkey" }).Class("stack"));
        // end

    [Example("Actions", "Forms of the speak button", "Read aloud in form A (a round white key, filled while it speaks) and form B (the word itself is the key, small bars while it speaks).", typeof(SpeakButton), typeof(PartForm), Wide = true)]
    private static IComponent SpeakFormsExample() =>
        // show
        Both(form => new El(Tag.Div,
            new SpeakButton("selamat pagi", "id-ID") { Form = form },
            new SpeakButton("terima kasih", "id-ID") { Form = form }).Class("cluster"));
        // end

    [Example("Forms", "Forms of the copy text", "Text to copy in form A (a round set-in field with a round key) and form B (the text above, the key with its word at full width).", typeof(CopyText), typeof(PartForm), Wide = true)]
    private static IComponent CopyFormsExample() =>
        // show
        Both(form => new El(Tag.Div,
            new CopyText("https://example.com/invite/4f9c2a7e") { Form = form },
            new CopyText("test-key-192.0.2.1-9c3f2e7a41d5") { Form = form }).Class("stack"));
        // end
}
