using System;
using System.Threading.Tasks;

namespace DeezerServer
{
    internal class Program
    {
        static async Task Main(string[] args)
        {
            Logger.Clear();

            Server server = new Server("http://localhost:5050/");

            Task serverTask = server.StartAsync();

            Logger.Info("Server je pokrenut.");
            Logger.Info("Probaj u browseru: http://localhost:5050/search?q=coldplay");
            Logger.Info("Pritisni ENTER za zaustavljanje servera...");

            Console.ReadLine();

            Logger.Info("Zaustavljanje servera...");

            server.Stop();

            await serverTask;

            Logger.Info("Server je zaustavljen.");
        }
    }
}