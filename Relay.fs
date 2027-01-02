module Relay

open System
open System.Diagnostics
open System.Net
open System.Net.Sockets
open System.Net.WebSockets
open System.Text
open System.Threading
open System.Threading.Tasks

// The Client only sees a loopback socket. The launch code is sent once inside the TLS channel.
type GameRelay() =
    let udp = new UdpClient(IPEndPoint(IPAddress.Loopback, 0))
    let socket = new ClientWebSocket()
    let lifetime = new CancellationTokenSource()

    let upload (token: CancellationToken) = task {
        let mutable endpoint = None
        while not token.IsCancellationRequested do
            let! packet = udp.ReceiveAsync(token)
            if endpoint.IsNone then
                endpoint <- Some packet.RemoteEndPoint
                udp.Connect(packet.RemoteEndPoint)
            if endpoint = Some packet.RemoteEndPoint then
                do! socket.SendAsync(ArraySegment<byte>(packet.Buffer), WebSocketMessageType.Binary, true, token)
    }

    let download (token: CancellationToken) = task {
        let buffer = Array.zeroCreate<byte> 65507
        let mutable offset = 0
        while not token.IsCancellationRequested do
            let! packet = socket.ReceiveAsync(ArraySegment<byte>(buffer, offset, buffer.Length - offset), token)
            if packet.MessageType <> WebSocketMessageType.Binary then
                failwith "The game relay closed"
            offset <- offset + packet.Count
            if packet.EndOfMessage then
                let! _ = udp.SendAsync(ReadOnlyMemory<byte>(buffer, 0, offset), token)
                offset <- 0
            elif offset = buffer.Length then
                failwith "Oversized game packet"
    }

    member _.Connect(year, code: string) = task {
        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20.0))
        let token = deadline.Token
        let port = (udp.Client.LocalEndPoint :?> IPEndPoint).Port
        socket.Options.SetRequestHeader("X-Mercury-Port", string port)
        socket.Options.SetRequestHeader("X-Mercury-Year", Types.versionString year)
        do! socket.ConnectAsync(Uri($"wss://gs.{Config.domain}/relay"), token)
        do! socket.SendAsync(ArraySegment<byte>(Encoding.ASCII.GetBytes code), WebSocketMessageType.Text, true, token)
        let reply = Array.zeroCreate<byte> 64
        let! response = socket.ReceiveAsync(ArraySegment<byte>(reply), token)
        let session = Encoding.ASCII.GetString(reply, 0, response.Count)
        if response.MessageType <> WebSocketMessageType.Text || not response.EndOfMessage ||
           session.Length <> 20 || not (session |> Seq.forall Char.IsAsciiLetterOrDigit) then
            failwith "Game admission was declined"
        return session
    }

    member _.Run(player: Process) = task {
        use proc = player
        let token = lifetime.Token
        let tasks = [| upload token :> Task; download token :> Task; proc.WaitForExitAsync(token) |]
        let! _ = Task.WhenAny(tasks)
        lifetime.Cancel()
        socket.Abort()
        try do! Task.WhenAll(tasks)
        with
        | :? OperationCanceledException | :? WebSocketException | :? SocketException -> ()
        | _ -> eprintfn "The game relay disconnected."
    }

    interface IDisposable with
        member _.Dispose() =
            lifetime.Cancel()
            socket.Dispose()
            udp.Dispose()
            lifetime.Dispose()
