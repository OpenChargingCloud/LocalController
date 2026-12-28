# Interop with openleadr-rs

[openleadr-rs](https://github.com/OpenLEADR/openleadr-rs) is the reference
implementation of OpenADR 3.1. `LocalControllerTests/OpenLEADRTests.cs` runs
this local controller as a VEN of its VTN: a controller as it is started
anywhere else, against a server nobody here wrote.

## Running it

It takes Docker, on Windows inside WSL: the VTN is reached at
`http://127.0.0.1:13000` from Windows as well. In this directory:

    docker compose up --detach --wait

Then, in the directory of the local controller - on Windows:

    $env:OPENLEADR_VTN_URL = "http://127.0.0.1:13000"
    dotnet test LocalControllerTests --filter TestCategory=OpenLEADR

and on Linux:

    OPENLEADR_VTN_URL=http://127.0.0.1:13000 dotnet test LocalControllerTests --filter TestCategory=OpenLEADR

And to take it all away again, here:

    docker compose down

Without `OPENLEADR_VTN_URL` the tests are ignored; with it, and no VTN there,
they fail. Another port is `OPENLEADR_PORT=13001 docker compose up ...`, and
what the VTN did is said by `docker compose logs vtn`.

Every test makes a program, a VEN and a login of its own and takes them away
again. The database is kept in memory, and is gone with `down`.

## Where it is not as the specification has it

Found with v0.2.9, each with a test that says so the day it changes.

| What | What it means here |
|---|---|
| The payload descriptors of an event come back without their `objectType`, which the specification requires. | They have to be read without it. |
| `?active=true` is not known: events that are over are listed, too. | They are read and reported on, and never taken for a limit in force. |
| An event there is a report on cannot be deleted: 409. | This controller reports on an event as soon as it reads it, so its report has to be deleted before a limit can be withdrawn. |
| A target may only have letters, digits, `_` and `-` in it. | The targets our own VTN grants, `ven:...`, cannot be used there. |
| A client secret in HTTP Basic is not form-decoded (RFC 6749, 2.3.1). | A secret for it may only have letters, digits, `-`, `.`, `_` and `~` in it. |

## A newer version

Change tag and digest in `docker-compose.yml` together; the digest is the one
`docker buildx imagetools inspect ghcr.io/openleadr/openleadr-rs:<tag>` names.
