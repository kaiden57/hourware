# hourware

lightweight steam hour farmer that sits in your tray

![hourware](screenshot.png)

flip the switch on a game and steam thinks you're playing it. nothing gets launched and you don't even need the game installed.

you can set how long each one runs (`2.5` is 2 and a half hours, `90m` works too) or just leave it on no limit. hit autostart on a game and it starts farming whenever you open hourware. there's a start with windows option in settings if you want it going all the time.

closing the window sends it to the tray and it keeps going. `INSERT` opens and closes the menu. right click the tray icon to quit.

### download

grab `hourware.exe` from [releases](../../releases), have steam open, run it. that's it.

windows might complain because the exe isn't signed. if you don't trust it, run `build.bat` and make your own, it uses the compiler windows already has.

### is it gonna steal my account

no. there's no login, and it doesn't touch your password or cookies. it just talks to the steam app you already have open. for every game you farm it runs a tiny hidden process that tells steam it's that game. all the code is in `src` if you wanna check.

### before you use it

- friends will see you in game, go invisible if you care
- turn a game off in hourware before you actually play it
- 32 games at once max
- automation is against steam's rules, so use it at your own risk

windows 10/11 only. not affiliated with valve.
