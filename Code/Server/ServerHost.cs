using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace Server
{
    public class ServerHost
    {
        private readonly int port;
        private TcpListener? listener;

        public ServerHost(int port)
        {
            this.port = port;
        }

        // Khởi động Server và chờ Client kết nối
        public async Task StartAsync()
        {
            listener = new TcpListener(IPAddress.Any, port);

            listener.Start();

            Console.WriteLine("Server dang chay...");
            Console.WriteLine("Port: " + port);
            Console.WriteLine("Dang cho Client ket noi...");

            while (true)
            {
                TcpClient client = await listener.AcceptTcpClientAsync();

                Console.WriteLine("Client da ket noi!");

                // Xử lý từng Client riêng biệt
                _ = Task.Run(async () =>
                {
                    try
                    {
                        ClientHandler handler = new ClientHandler(client);

                        await handler.HandleAsync();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("Loi Client: " + ex.Message);
                        client.Close();
                    }
                });
            }
        }
    }
}