using System;
using System.Threading.Tasks;

namespace Server
{
    internal class Program
    {
        static async Task Main(string[] args)
        {
            Console.WriteLine("================================");
            Console.WriteLine("       FILE DOWNLOAD SERVER");
            Console.WriteLine("================================");

            ServerHost server = new ServerHost(5000);

            await server.StartAsync();
        }
    }
}