module Arguments

open Paths
open Types

let parseYear =
    function
    | "2013" -> Some Client2013
    | "2016" -> Some Client2016
    | _ -> None

// an optional 2013 or 2016 year comes first, defaulting to 2013; everything after it is passed to the program
let commandYear (args: string array) =
    match args |> Array.tryHead |> Option.bind parseYear with
    | Some year -> year, Array.tail args
    | None -> Client2013, args

// Mercury Core issues each play session a single-use 20-character launch code made of lowercase alphanumeric characters.
let isValidTicket (ticket: string) =
    ticket.Length = 20
    && (ticket |> Seq.forall (fun c -> (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z')))

// Parse the "2013" / "2016" client version prefix from a launcher URI,
// e.g. "mercury-launcher:2016<rest>" -> ticket "<rest>".
let parseLauncherArgument (mainArg: string) =
    let prefix = $"{launcherScheme}:"

    if not (mainArg.StartsWith prefix) then
        Error $"The first argument must be a {launcherScheme} URL."
    elif mainArg.Length < prefix.Length + 4 then
        Error "The ticket must start with 2013 or 2016."
    else
        let value = mainArg.Substring prefix.Length
        let ticket = value.Substring 4

        match parseYear (value.Substring(0, 4)) with
        | None -> Error "The ticket must start with 2013 or 2016."
        | Some year when not (isValidTicket ticket) -> Error "The ticket must be 20 lowercase letters or digits."
        | Some year -> Ok(ticket, year)
