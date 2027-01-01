using System;
using System.Linq;
using System.Threading.Tasks;

namespace SteamP2PProbe;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        switch (args.FirstOrDefault())
        {
            case "selftest":
                return await SelfTest.RunAsync();
            case "peer":
                return SelfTest.RunPeer(args[1], ulong.Parse(args[2]), ulong.Parse(args[3]));
            case "join":
                return await JoinTest.RunAsync();
            default:
                Console.WriteLine("Usage: SteamP2PProbe join | selftest");
                return 2;
        }
    }
}
