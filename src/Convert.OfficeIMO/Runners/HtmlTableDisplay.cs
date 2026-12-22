// OfficeIMO 4.0.1 fails to convert HTML to PDF with "Canvas structure spans are valid only for table cells" when
// CSS displays a table, row group or row as a block, as responsive styles such as
// table { display: block; overflow-x: auto } do, and the table has a cell with a colspan or rowspan. A PDF can't
// scroll a wide table anyway, so that HTML is converted again with its tables shown as tables.
//
// Remove this class and its use in WordRunner.Html once Convert is on the first OfficeIMO release after 4.0.1 that
// has https://github.com/EvotecIT/OfficeIMO/pull/4676.
// ConversionTests.OfficeImoStillRejectsSpansInBlockTables fails on that release, as the reminder.
static class HtmlTableDisplay
{
    const string style =
        "<style>" +
        "table{display:table!important}" +
        "thead{display:table-header-group!important}" +
        "tbody{display:table-row-group!important}" +
        "tfoot{display:table-footer-group!important}" +
        "tr{display:table-row!important}" +
        "</style>";

    public static bool IsSpanFailure(Exception exception) =>
        exception is ArgumentException &&
        exception.Message.StartsWith("Canvas structure spans are valid only for table cells", StringComparison.Ordinal);

    // The style goes at the end of the head, after the page's own styles. Put before a doctype it would switch the
    // page to quirks mode.
    public static string AsTables(string html)
    {
        var head = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (head < 0)
        {
            return style + html;
        }

        return html.Insert(head, style);
    }
}
