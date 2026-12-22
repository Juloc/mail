using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Base.Data;
using Mail.Organize;

namespace Mail.Tests;

/// <summary>
/// Deleting for good stands behind one switch (<see cref="OrganizeSwitches"/>), off unless it is switched on. Off: the trash list offers only "Wiederherstellen", the tool <c>delete_forever</c> is not listed and cannot be run, the
/// service and the posts refuse, and nothing is deleted. On: all of it is there.
/// </summary>
public class DeleteSwitchTests
{
    private const string Trash = "[Gmail]/Trash";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(ToolHarness H, Person Mia, Data.Mailbox.MailHeader Mail)> StartAsync(bool? deleteForever)
    {
        var h = await ToolHarness.StartAsync(deleteForever: deleteForever);
        var mia = await h.AddAsync("Mia");
        await OrganizeTests.SeedRolesAsync(h, mia.Id, mia.Account);
        var mail = await OrganizeTests.MailAsync(h, h.Server, mia.Id, mia.Account, Trash, "In the bin");
        return (h, mia, mail);
    }

    private static async Task<JsonNode> RpcAsync(ToolHarness h, Person who, string method, object parameters)
    {
        var rpc = JsonSerializer.Serialize(new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = parameters });
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/mcp/v1") { Content = new StringContent(rpc, Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + who.Bearer);
        var response = await h.Kit.Client.SendAsync(request, Ct);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;
    }

    private static async Task<string[]> ToolsAsync(ToolHarness h, Person who) =>
        [.. (await RpcAsync(h, who, "tools/list", new { all = true }))["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>())];

    private static async Task<string> TrashPageAsync(ToolHarness h, Person who) =>
        await (await h.Kit.Client.SendAsync(h.Kit.Get("/trash", who.Session), Ct)).Content.ReadAsStringAsync(Ct);

    private static async Task<string> RowAsync(ToolHarness h, Person who) =>
        (await h.Data.Write.QueryAsync("select row_id from mail_header where owner_id = $1 and folder_id = $2", r => r.GetGuid(0), Ct, who.Id, Trash)).Single().ToString("D");

    [Fact]
    public async Task Without_the_switch_nothing_deletes_for_good()
    {
        var (h, mia, mail) = await StartAsync(deleteForever: null);          // the app's own: off
        await using var _ = h;
        Assert.False(h.Svc<OrganizeSwitches>().DeleteForever);

        var page = await TrashPageAsync(h, mia);
        Assert.Contains("In the bin", page);
        Assert.Contains("restore", page);
        Assert.DoesNotContain("delete_forever", page);

        var tools = await ToolsAsync(h, mia);
        Assert.Contains("trash_mail", tools);
        Assert.DoesNotContain("delete_forever", tools);
        var call = await RpcAsync(h, mia, "tools/call", new { name = "delete_forever", arguments = new { account = mia.Account, folder = Trash, ids = new[] { mail.GmailId } } });
        Assert.Equal("unknown_tool", call["error"]!["data"]!["code"]!.GetValue<string>());

        Assert.Equal("organize.delete_off", (await h.RunAsync(mia, h.Svc<DeleteForever>(), new MailSelection(mia.Account, Trash, [mail.GmailId]))).Error!.Code);
        var row = await RowAsync(h, mia);
        foreach (var action in new[] { "delete_forever", "delete_forever_yes" })
        {
            var post = await OrganizeTests.PostFieldsAsync(h, mia, "/mail/act", [new("do", action), new("m", row), new("next", "/trash")]);
            Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        }
        Assert.Empty(h.Server.Deleted);
    }

    [Fact]
    public async Task With_the_switch_the_list_and_the_tool_offer_it()
    {
        var (h, mia, _) = await StartAsync(deleteForever: true);
        await using var disposing = h;

        Assert.Contains("delete_forever", await TrashPageAsync(h, mia));
        Assert.Contains("delete_forever", await ToolsAsync(h, mia));
        var confirm = await OrganizeTests.PostFieldsAsync(h, mia, "/mail/act", [new("do", "delete_forever"), new("m", await RowAsync(h, mia)), new("next", "/trash")]);
        Assert.Contains("delete_forever_yes", await confirm.Content.ReadAsStringAsync(Ct));
        Assert.Empty(h.Server.Deleted);
    }
}
