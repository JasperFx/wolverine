using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

public static class Base64Url
{
    public static string Encode(string text)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-')
            .Replace('/', '_');
    }

    public static string Decode(string text)
    {
        text = text.Replace('_', '/').Replace('-', '+');
        switch (text.Length % 4)
        {
            case 2:
                text += "==";
                break;
            case 3:
                text += "=";
                break;
        }
        return Encoding.UTF8.GetString(Convert.FromBase64String(text));
    }
}

public class set_up_virtual_hosts
{
    /*
        (the management port is RabbitTesting.LaneManagementPort, the compose broker's unless a gate lane says otherwise)
        jeremymiller@CritterMaster wolverine % curl -u guest:guest -X PUT http://localhost:<management port>/api/vhosts/vh1
       jeremymiller@CritterMaster wolverine % curl -u guest:guest -X PUT http://localhost:<management port>/api/vhosts/vh2
       jeremymiller@CritterMaster wolverine % curl -u guest:guest -X PUT http://localhost:<management port>/api/vhosts/vh3
     */
    
    
    [Fact]
    public async Task try_it_out()
    {
        var vhname = "vh1";
        
        var response = await declareVirtualHost(vhname);

        Debug.WriteLine(response);
    }

    private static async Task<HttpResponseMessage> declareVirtualHost(string vhname)
    {
        var credentials = new NetworkCredential("guest", "guest");
        using var handler = new HttpClientHandler { Credentials = credentials };
        using var client = new HttpClient(handler);
        

        var request = new HttpRequestMessage(HttpMethod.Put, $"http://localhost:{RabbitTesting.LaneManagementPort}/api/vhosts/{vhname}");
        

        var response = await client.SendAsync(request);
        return response;
    }
}