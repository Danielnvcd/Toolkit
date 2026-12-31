<#
    Toolkit.Shares.psm1
    Carpetas compartidas: olvidar las contrasenas guardadas y cortar accesos.

    EL PROBLEMA: "le quite el acceso a la carpeta (o borre la unidad) y sigue
    entrando con la misma contrasena". Puede venir de dos sitios:

      EN EL EQUIPO QUE ENTRA (cliente), la contrasena vive en varios lugares:
        - Administrador de credenciales (lo que gestiona cmdkey)
        - conexiones SMB ya abiertas (net use), con o sin letra de unidad
        - unidades persistentes en HKCU\Network, que reconectan al iniciar sesion
        - tickets Kerberos, si el equipo esta en dominio
        - la sesion SMB en cache del servicio Estacion de trabajo
      EN EL EQUIPO QUE COMPARTE (servidor), una sesion abierta conserva los
      permisos que tenia al conectarse hasta que se cierra.

    TODO ESTO ES POR USUARIO Y POR SESION. El toolkit va elevado, a menudo con
    otra cuenta: ejecutar cmdkey o net use tal cual limpiaria las credenciales
    del tecnico y no las del agente. Por eso el trabajo se hace con una tarea
    programada de un solo uso DENTRO de la sesion de quien tiene el escritorio.

    Nunca se leen ni se registran contrasenas: solo servidor y nombre de usuario.
#>

if (-not (Get-Command 'Write-Log' -ErrorAction SilentlyContinue)) {
    Import-Module (Join-Path $PSScriptRoot 'Toolkit.Core.psm1') -Force -DisableNameChecking -Global
}

# Script que corre en la sesion del usuario. Lee in.json y deja out.json en -Dir.
# La salida de cmdkey y net use esta traducida: solo se buscan patrones que no
# cambian con el idioma ("Domain:target=", "\\servidor\recurso").
$script:UserWorker = @'
param([string]$Dir)
$in = Get-Content -LiteralPath (Join-Path $Dir 'in.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$servers = @($in.Servers | Where-Object { $_ })

function Get-ServerName([string]$Text) { return ($Text.Trim() -replace '^\\+', '' -replace '\\.*$', '').ToLower() }

function Read-Credentials {
    $list = @(); $cur = $null; $n = 0
    foreach ($line in @(& cmdkey.exe /list 2>$null)) {
        if ($line -match '\b(\w+):(target|interactive)=(.+?)\s*$') {
            $cur = [pscustomobject]@{ Kind = $Matches[1]; Key = $Matches[2]; Target = $Matches[3]; Server = (Get-ServerName $Matches[3]); User = '' }
            $list += $cur; $n = 0
        } elseif ($cur -and $line.Trim()) {
            $n++   # tras el destino vienen, por orden, tipo y usuario
            if ($n -eq 2 -and $line -match '^[^:]+:\s*(.+?)\s*$') { $cur.User = $Matches[1] }
        }
    }
    # Domain = credenciales de Windows, las que usa SMB. Fuera TERMSRV (escritorio
    # remoto) y runas. Las genericas son de otras apps (Office, Git...): solo
    # cuentan si apuntan expresamente a una ruta de red.
    return @($list | Where-Object {
        $_.Key -eq 'target' -and $_.Target -notmatch '^TERMSRV/' -and
        ($_.Kind -eq 'Domain' -or $_.Target -match '^\\\\')
    })
}

function Read-Links {
    $list = @()
    foreach ($line in @(& net.exe use 2>$null)) {
        if ($line -match '(?:\b([A-Za-z]:)\s+)?(\\\\[^\\\s]+\\.+?)(?:\s{2,}|\s*$)') {
            $list += [pscustomobject]@{ Drive = "$($Matches[1])"; Path = $Matches[2]; Server = (Get-ServerName $Matches[2]) }
        }
    }
    foreach ($k in @(Get-ChildItem -LiteralPath 'HKCU:\Network' -ErrorAction SilentlyContinue)) {
        $drive = $k.PSChildName + ':'
        $path = "$($k.GetValue('RemotePath'))"
        if ($path -and @($list | Where-Object { $_.Drive -eq $drive }).Count -eq 0) {
            $list += [pscustomobject]@{ Drive = $drive; Path = $path; Server = (Get-ServerName $path) }
        }
    }
    return $list
}

function Get-Addresses([string[]]$Names) {
    # Todas las consultas DNS a la vez y con tope: un servidor apagado no debe frenar el resto.
    $jobs = @{}; $res = @{}
    foreach ($n in $Names) { try { $jobs[$n] = [Net.Dns]::GetHostAddressesAsync($n) } catch { } }
    $sw = [Diagnostics.Stopwatch]::StartNew()
    foreach ($n in $Names) {
        $res[$n] = @()
        if (-not $jobs[$n]) { continue }
        try {
            if ($jobs[$n].Wait([Math]::Max(0, 4000 - [int]$sw.ElapsedMilliseconds))) { $res[$n] = @($jobs[$n].Result | ForEach-Object { "$_" }) }
        } catch { }
    }
    return $res
}

function Expand-Servers([string[]]$Selected, [string[]]$Known) {
    # El mismo equipo puede estar guardado como SRV, srv.empresa.local y 10.0.0.5.
    # Solo se anaden nombres que ya constan en este equipo y son la misma maquina.
    $all = @($Selected + $Known | Where-Object { $_ -and $_ -notmatch '[*/:]' } | Select-Object -Unique)
    $ip = Get-Addresses $all
    $isIp = '^\d+(\.\d+){3}$'
    $res = @($Selected)
    foreach ($k in $all) {
        if ($res -contains $k) { continue }
        foreach ($s in $Selected) {
            $same = @($ip[$s] | Where-Object { $_ -and $ip[$k] -contains $_ }).Count -gt 0
            # Sin DNS: SRV y srv.empresa.local cuentan como el mismo.
            if (-not $same -and $s -notmatch $isIp -and $k -notmatch $isIp) { $same = ($k -like "$s.*" -or $s -like "$k.*") }
            if ($same) { $res += $k; break }
        }
    }
    return $res
}

function Clear-ExplorerView([string[]]$Names, [string[]]$Drives) {
    # Una ventana abierta en la carpeta vuelve a conectar al instante. No se cierra
    # (puede tener otras pestanas): se lleva a la carpeta personal.
    $n = 0
    try {
        foreach ($w in @((New-Object -ComObject Shell.Application).Windows())) {
            try {
                $path = "$($w.Document.Folder.Self.Path)"
                if (-not $path) { continue }
                $hit = if ($path -match '^\\\\') { $Names -contains (Get-ServerName $path) } else { $path.Length -ge 2 -and $Drives -contains $path.Substring(0, 2) }
                if ($hit) { $w.Navigate($env:USERPROFILE); $n++ }
            } catch { }
        }
    } catch { }
    if ($n -gt 0) { Start-Sleep -Milliseconds 800 }
    return $n
}

$removed = @(); $failed = @()
if ($in.Mode -eq 'clear') {
    $known = @(@(Read-Links) + @(Read-Credentials) | ForEach-Object { $_.Server }) + @($in.Known)
    $servers = @(Expand-Servers $servers $known)
    $drives = @(Read-Links | Where-Object { $_.Drive -and $servers -contains $_.Server } | ForEach-Object { $_.Drive })
    $windows = Clear-ExplorerView $servers $drives
    if ($windows -gt 0) { $removed += "$windows ventana(s) del Explorador sacadas de esa carpeta" }

    foreach ($l in @(Read-Links | Where-Object { $servers -contains $_.Server })) {
        $what = if ($l.Drive) { $l.Drive } else { $l.Path }
        $null = & net.exe use $what /delete /y 2>&1
        if ($l.Drive) { Remove-Item -LiteralPath ('HKCU:\Network\' + $l.Drive.TrimEnd(':')) -Recurse -Force -ErrorAction SilentlyContinue }
        $removed += ("conexion {0} {1}" -f $l.Drive, $l.Path)
    }
    # Conexiones sin letra que net use no siempre lista: la interna y la del servidor entero.
    foreach ($s in $servers) {
        if ($s -eq '*') { continue }
        $null = & net.exe use "\\$s\IPC$" /delete /y 2>&1
        $null = & net.exe use "\\$s" /delete /y 2>&1
    }

    foreach ($c in @(Read-Credentials | Where-Object { $servers -contains $_.Server })) {
        $null = & cmdkey.exe "/delete:$($c.Target)" 2>&1
        $removed += ("contrasena guardada de {0} (usuario {1})" -f $c.Target, $c.User)
    }

    # Rastro de esas carpetas en el Explorador.
    $mp = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\MountPoints2'
    foreach ($k in @(Get-ChildItem -LiteralPath $mp -ErrorAction SilentlyContinue)) {
        if ($k.PSChildName -match '^##([^#]+)#' -and $servers -contains $Matches[1].ToLower()) {
            Remove-Item -LiteralPath $k.PSPath -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    if ($in.PurgeKerberos) { $null = & klist.exe purge 2>&1; $removed += 'tickets Kerberos de la sesion' }

    # Se vuelve a leer: vale lo que queda, no lo que dijeron los comandos.
    foreach ($c in @(Read-Credentials | Where-Object { $servers -contains $_.Server })) { $failed += "contrasena guardada de $($c.Target)" }
    foreach ($l in @(Read-Links       | Where-Object { $servers -contains $_.Server })) { $failed += "conexion $($l.Drive) $($l.Path)" }
}

$out = [pscustomobject]@{ Credentials = @(Read-Credentials); Links = @(Read-Links); Removed = $removed; Failed = $failed; Servers = $servers }
$tmp = Join-Path $Dir 'out.tmp'
[IO.File]::WriteAllText($tmp, ($out | ConvertTo-Json -Depth 4), (New-Object Text.UTF8Encoding($false)))
[IO.File]::Move($tmp, (Join-Path $Dir 'out.json'))
'@

#region ---------- Interno ----------

function Get-DesktopUser {
    <# Quien tiene el escritorio en esta sesion de Windows (el dueno de explorer.exe), aunque el toolkit corra con otra cuenta. #>
    $mine = [Diagnostics.Process]::GetCurrentProcess().SessionId
    $procs = @()
    try { $procs = @(Get-CimInstance Win32_Process -Filter "Name='explorer.exe'" -ErrorAction Stop) } catch { }
    $p = @($procs | Where-Object { $_.SessionId -eq $mine }) | Select-Object -First 1
    # Como SYSTEM (sesion 0) no hay escritorio propio: vale el unico que haya.
    if (-not $p -and $mine -eq 0) { $p = $procs | Select-Object -First 1 }
    if (-not $p) { return $null }
    try {
        $sid = (Invoke-CimMethod -InputObject $p -MethodName GetOwnerSid -ErrorAction Stop).Sid
        $own = Invoke-CimMethod -InputObject $p -MethodName GetOwner -ErrorAction Stop
        $dir = Get-RegValue -Path "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\$sid" -Name 'ProfileImagePath'
        if (-not $sid -or -not $dir) { return $null }
        return [pscustomobject]@{ Sid = $sid; Name = "$($own.Domain)\$($own.User)"; SessionId = [int]$p.SessionId; Temp = (Join-Path $dir 'AppData\Local\Temp') }
    } catch { return $null }
}

function Invoke-ShareWorker {
    <# Ejecuta UserWorker en la sesion de -User y devuelve su resultado. Lanza una excepcion si no contesta. #>
    param([Parameter(Mandatory)]$User, [ValidateSet('list', 'clear')][string]$Mode = 'list',
          [string[]]$Servers = @(), [string[]]$Known = @(), [switch]$PurgeKerberos, [int]$TimeoutSeconds = 60)

    $id  = 'Toolkit-Shares-' + [guid]::NewGuid().ToString('N')
    $dir = Join-Path $User.Temp $id
    $utf8 = New-Object Text.UTF8Encoding($true)
    $folder = $null
    New-Item -ItemType Directory -Path $dir -ErrorAction Stop | Out-Null
    try {
        [IO.File]::WriteAllText((Join-Path $dir 'run.ps1'), $script:UserWorker, $utf8)
        $json = [pscustomobject]@{ Mode = $Mode; Servers = @($Servers); Known = @($Known); PurgeKerberos = $PurgeKerberos.IsPresent } | ConvertTo-Json
        [IO.File]::WriteAllText((Join-Path $dir 'in.json'), $json, $utf8)

        # COM en vez de Register-ScheduledTask: ese modulo tarda mas de 2 s en cargar.
        $svc = New-Object -ComObject Schedule.Service
        $svc.Connect()
        $folder = $svc.GetFolder('\')
        $def = $svc.NewTask(0)
        $def.Principal.UserId    = $User.Sid
        $def.Principal.LogonType = 3        # con el token de la sesion abierta: no hace falta su contrasena
        $def.Principal.RunLevel  = 0        # sin elevar: elevado, Windows usa OTRAS conexiones de red
        $def.Settings.DisallowStartIfOnBatteries = $false
        $def.Settings.StopIfGoingOnBatteries     = $false
        $def.Settings.ExecutionTimeLimit         = 'PT5M'
        $act = $def.Actions.Create(0)
        $act.Path      = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $act.Arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File "{0}" -Dir "{1}"' -f (Join-Path $dir 'run.ps1'), $dir
        $task = $folder.RegisterTaskDefinition($id, $def, 2, $null, $null, 3)
        $null = $task.RunEx($null, 4, $User.SessionId, $null)   # 4 = en esa sesion concreta

        $out = Join-Path $dir 'out.json'
        $sw = [Diagnostics.Stopwatch]::StartNew()
        while (-not (Test-Path -LiteralPath $out)) {
            if ($sw.Elapsed.TotalSeconds -gt $TimeoutSeconds) { throw "la sesion de $($User.Name) no respondio en $TimeoutSeconds s" }
            Start-Sleep -Milliseconds 150
        }
        return (Get-Content -LiteralPath $out -Raw -Encoding UTF8 | ConvertFrom-Json)
    } finally {
        if ($folder) { try { $folder.DeleteTask($id, 0) } catch { } }
        foreach ($f in 'run.ps1', 'in.json', 'out.json', 'out.tmp') { Remove-Item -LiteralPath (Join-Path $dir $f) -Force -ErrorAction SilentlyContinue }
        try { [IO.Directory]::Delete($dir) } catch { }
    }
}

function Get-LiveSmbConnection {
    <# Conexiones SMB vivas de TODAS las sesiones del equipo (exige administrador). #>
    try { return @(Get-CimInstance -Namespace 'root/Microsoft/Windows/SMB' -ClassName MSFT_SmbConnection -ErrorAction Stop) } catch { return @() }
}

function Test-RunningFromNetwork {
    <# $true si el propio toolkit se abrio desde una carpeta de red: cortarla lo dejaria colgado. #>
    try {
        $exe = [Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
        if ($exe -like '\\*') { return $true }
        return ((New-Object IO.DriveInfo ([IO.Path]::GetPathRoot($exe))).DriveType -eq 'Network')
    } catch { return $false }
}

#endregion

#region ---------- Este equipo entra en otros ----------

function Get-SavedShareAccess {
    <# Una fila por servidor con contrasena guardada, unidad o conexion abierta en la sesion del usuario. Solo lectura. #>
    [CmdletBinding()]
    param()

    $user = Get-DesktopUser
    if (-not $user) { throw 'No hay ningun usuario con el escritorio abierto en esta sesion.' }
    $r = Invoke-ShareWorker -User $user -Mode list

    $map = [ordered]@{}
    $row = { param($s) if (-not $map.Contains($s)) { $map[$s] = @{ Users = @(); Links = @() } }; $map[$s] }
    foreach ($c in @($r.Credentials | Where-Object { $_ })) { (& $row $c.Server).Users += $c.User }
    foreach ($l in @($r.Links       | Where-Object { $_ })) { (& $row $l.Server).Links += ("$($l.Drive) $($l.Path)").Trim() }
    foreach ($c in Get-LiveSmbConnection) {
        $e = & $row ("$($c.ServerName)".ToLower())
        $path = "\\$($c.ServerName)\$($c.ShareName)"
        if (@($e.Links | Where-Object { $_ -like "*$path" }).Count -eq 0) { $e.Links += $path }
    }
    foreach ($s in $map.Keys) {
        [pscustomobject]@{
            Server        = $s
            SavedPassword = ($map[$s].Users.Count -gt 0)
            User          = (@($map[$s].Users | Select-Object -Unique) -join ', ')
            Links         = (@($map[$s].Links | Select-Object -Unique) -join ', ')
            Account       = $user.Name
        }
    }
}

function Show-SavedShareAccess {
    [CmdletBinding()]
    param()
    Write-Log 'ACCESOS GUARDADOS A CARPETAS COMPARTIDAS' -Level STEP
    try { $rows = @(Get-SavedShareAccess) }
    catch { Write-Log "  x $($_.Exception.Message)" -Level ERROR; return }
    if ($rows.Count -eq 0) { Write-Log '  + Ninguna contrasena, unidad ni conexion de red guardada' -Level OK; return }
    Write-Log "  Usuario de Windows: $($rows[0].Account)" -Level INFO
    foreach ($r in $rows) {
        Write-Log ("  - {0,-28} {1}" -f $r.Server, $(if ($r.SavedPassword) { "contrasena guardada: $($r.User)" } else { 'sin contrasena guardada' })) -Level $(if ($r.SavedPassword) { 'WARN' } else { 'INFO' })
        if ($r.Links) { Write-Log "      $($r.Links)" -Level INFO }
    }
}

function Clear-SavedShareAccess {
    <#
        Olvida por completo el acceso a uno o varios servidores: contrasena
        guardada (cmdkey), unidades, conexiones abiertas y tickets. Lo demas del
        Administrador de credenciales (Office, Git, escritorio remoto) no se toca.
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string[]]$Servers)

    $Servers = @($Servers | ForEach-Object { ("$_".Trim() -replace '^\\+', '' -replace '\\.*$', '').ToLower() } | Where-Object { $_ } | Select-Object -Unique)
    Write-Log ("OLVIDAR ACCESO A: {0}" -f ($Servers -join ', ')) -Level STEP
    if ($Servers.Count -eq 0) { Write-Log '  x Indica al menos un servidor' -Level ERROR; return $false }
    if (Test-ReportOnly) { Write-Log '  ! MODO REPORTE: sin cambios' -Level WARN; return $false }

    $user = Get-DesktopUser
    if (-not $user) { Write-Log '  x No hay ningun usuario con el escritorio abierto en esta sesion' -Level ERROR; return $false }
    Write-Log "  Usuario de Windows: $($user.Name)" -Level INFO

    $domain = $false
    try { $domain = [bool](Get-CimInstance Win32_ComputerSystem -Property PartOfDomain -ErrorAction Stop).PartOfDomain } catch { }
    $known = @(Get-LiveSmbConnection | ForEach-Object { "$($_.ServerName)".ToLower() } | Select-Object -Unique)
    try { $r = Invoke-ShareWorker -User $user -Mode clear -Servers $Servers -Known $known -PurgeKerberos:$domain }
    catch {
        Write-Log "  x No se pudo limpiar: $($_.Exception.Message)" -Level ERROR
        Add-Result -Module 'Shares' -Task 'Olvidar acceso' -Status 'FALLO' -Message $_.Exception.Message
        return $false
    }
    $alias = @($r.Servers | Where-Object { $_ -and $Servers -notcontains $_ })
    if ($alias.Count -gt 0) { Write-Log "  i Mismo equipo con otro nombre, incluido tambien: $($alias -join ', ')" -Level INFO; $Servers += $alias }
    foreach ($x in @($r.Removed | Where-Object { $_ })) { Write-Log "  + Eliminado: $x" -Level OK }
    if (@($r.Removed | Where-Object { $_ }).Count -eq 0) { Write-Log '  = No habia contrasenas ni unidades guardadas para esos servidores' -Level INFO }
    $failed = @($r.Failed | Where-Object { $_ })

    # Lo que queda es la sesion SMB en cache del servicio Estacion de trabajo: con
    # ella se sigue entrando sin contrasena. Se le da un momento y, si no, se reinicia.
    $live = { @(Get-LiveSmbConnection | Where-Object { $Servers -contains "$($_.ServerName)".ToLower() }) }
    $left = @(& $live)
    for ($i = 0; $i -lt 6 -and $left.Count -gt 0; $i++) { Start-Sleep -Milliseconds 500; $left = @(& $live) }
    if ($left.Count -gt 0) {
        if (Test-RunningFromNetwork) {
            Write-Log '  ! Queda una conexion abierta y el toolkit se esta ejecutando desde la red: copialo al disco y repite.' -Level WARN
        } else {
            Write-Log '  . Queda una conexion abierta: reiniciando el servicio Estacion de trabajo...' -Level INFO
            try { Restart-Service -Name LanmanWorkstation -Force -ErrorAction Stop; Write-Log '  + Conexiones de red cerradas' -Level OK }
            catch { Write-Log "  ! No se pudo reiniciar el servicio: $($_.Exception.Message)" -Level WARN }
            $left = @(& $live)
        }
    }
    foreach ($c in $left) { $failed += "conexion viva a \\$($c.ServerName)\$($c.ShareName) ($($c.UserName))" }

    if ($failed.Count -gt 0) {
        foreach ($f in $failed) { Write-Log "  x Sigue ahi: $f" -Level ERROR }
        Write-Log '  Cierra la sesion de Windows (o reinicia) y vuelve a comprobar.' -Level WARN
        Add-Result -Module 'Shares' -Task 'Olvidar acceso' -Status 'FALLO' -Message ($failed -join '; ')
        return $false
    }
    Write-Log '  + Acceso olvidado. La proxima vez Windows tendra que pedir usuario y contrasena.' -Level OK
    Write-Log '  i Si entra SIN pedirla, ya no es por algo guardado aqui: el otro equipo acepta la cuenta de Windows' -Level INFO
    Write-Log '    (mismo usuario y contrasena en los dos, o dominio) o permite Invitado/Todos. Quita alli el permiso' -Level INFO
    Write-Log '    y usa "Desconectar a todos" en el equipo que comparte la carpeta.' -Level INFO
    Add-Result -Module 'Shares' -Task 'Olvidar acceso' -Status 'CAMBIADO' -Message ($Servers -join ', ')
    return $true
}

#endregion

#region ---------- Otros entran en este equipo ----------

function Show-ShareServerReport {
    <# Que comparte este equipo, con que permisos, y quien esta conectado ahora. Solo lectura. #>
    [CmdletBinding()]
    param()

    Write-Log 'QUIEN ENTRA A ESTE EQUIPO' -Level STEP
    $everyone = ''
    try { $everyone = (New-Object Security.Principal.SecurityIdentifier('S-1-1-0')).Translate([Security.Principal.NTAccount]).Value } catch { }
    try {
        $shares = @(Get-SmbShare -ErrorAction Stop | Where-Object { -not $_.Special })
        if ($shares.Count -eq 0) { Write-Log '  (este equipo no comparte ninguna carpeta)' -Level INFO }
        foreach ($s in $shares) {
            Write-Log ("  \\{0}\{1}  ->  {2}" -f $env:COMPUTERNAME, $s.Name, $s.Path) -Level INFO
            foreach ($a in @(Get-SmbShareAccess -Name $s.Name -ErrorAction SilentlyContinue)) {
                $open = ($a.AccountName -eq $everyone -and "$($a.AccessControlType)" -eq 'Allow')
                Write-Log ("      {0,-34} {1} {2}{3}" -f $a.AccountName, $a.AccessControlType, $a.AccessRight,
                           $(if ($open) { '   ! cualquier cuenta valida; decide solo la pestana Seguridad' } else { '' })) -Level $(if ($open) { 'WARN' } else { 'INFO' })
            }
        }
    } catch { Write-Log "  x No se pudieron leer las carpetas: $($_.Exception.Message)" -Level ERROR }

    try {
        $guest = Get-CimInstance Win32_UserAccount -Filter "LocalAccount=True AND SID LIKE '%-501'" -ErrorAction Stop
        if ($guest -and -not $guest.Disabled) { Write-Log "  ! La cuenta '$($guest.Name)' esta HABILITADA: puede dejar entrar sin contrasena" -Level WARN }
    } catch { }

    try {
        $sessions = @(Get-SmbSession -ErrorAction Stop)
        if ($sessions.Count -eq 0) { Write-Log '  + Nadie conectado ahora mismo' -Level OK }
        foreach ($x in $sessions) { Write-Log ("  * Conectado: {0} desde {1} ({2} archivo(s) abierto(s))" -f $x.ClientUserName, $x.ClientComputerName, $x.NumOpens) -Level WARN }
    } catch { Write-Log "  x No se pudieron leer las sesiones: $($_.Exception.Message)" -Level ERROR }
}

function Close-ShareSession {
    <#
        Cierra todas las sesiones de red abiertas contra este equipo. Quien vuelva
        a entrar lo hace con los permisos de AHORA, no con los que tenia.
    #>
    [CmdletBinding()]
    param()
    Write-Log 'DESCONECTAR A TODOS DE ESTE EQUIPO' -Level STEP
    if (Test-ReportOnly) { Write-Log '  ! MODO REPORTE: sin cambios' -Level WARN; return $false }
    try { $sessions = @(Get-SmbSession -ErrorAction Stop) }
    catch { Write-Log "  x $($_.Exception.Message)" -Level ERROR; return $false }
    if ($sessions.Count -eq 0) { Write-Log '  = No habia nadie conectado' -Level OK; return $true }
    $ok = $true
    foreach ($x in $sessions) {
        try { Close-SmbSession -SessionId $x.SessionId -Force -ErrorAction Stop; Write-Log "  + Desconectado: $($x.ClientUserName) desde $($x.ClientComputerName)" -Level OK }
        catch { Write-Log "  x $($x.ClientUserName): $($_.Exception.Message)" -Level ERROR; $ok = $false }
    }
    Write-Log '  i Si alguien vuelve a entrar y no deberia, aun tiene permiso: quitalo en la carpeta (Compartir Y Seguridad) o cambia la contrasena de esa cuenta.' -Level INFO
    Add-Result -Module 'Shares' -Task 'Desconectar sesiones' -Status $(if ($ok) { 'CAMBIADO' } else { 'FALLO' }) -Message "$($sessions.Count) sesion(es)"
    return $ok
}

#endregion

Export-ModuleMember -Function @(
    'Get-SavedShareAccess', 'Show-SavedShareAccess', 'Clear-SavedShareAccess',
    'Show-ShareServerReport', 'Close-ShareSession'
)
