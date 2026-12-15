# Control page setup (D-090)

The control page (**Pure Heart Event Live Management Studio**) is a phone page on Cloudflare. From it you can:

- turn the Azure Studio PC on and off;
- see whether the PC and EventStudio are ready;
- manage events once EventStudio is running: create events, share guest links, change guest PINs, use the phone as
  the camera, and send a camera link to another device (D-092: the PC's own host page is gone).

| Piece | Value |
|---|---|
| Address | `https://livesetup.pureheartevents.com.au` |
| Worker | `eventstudio-control` (this repo's `tools/cloudflare/control-worker.js`) |
| KV namespace | `eventstudio-control`: the PIN's hash and the wrong-PIN counters, nothing else |
| Sign-in | a 6–8 digit PIN, set from EventStudio. 5 wrong tries from one address mean a 15-minute wait; 30 wrong tries in total mean a 1-hour wait. Signed in for 12 hours. A new PIN signs every phone out |
| Azure access | an app registration that may only read, start and deallocate **this one VM** |

Order: **A** Azure (you), **B** the Windows PC (you), **C** Cloudflare (you, or ask Claude to do it with the
Cloudflare connector; it only creates new things), **D** EventStudio.

Write the values from A down somewhere private, such as a password manager. Never paste a secret into a chat.

---

## A. Azure portal (about 15 minutes)

### A1. Note the VM's details
1. Go to portal.azure.com → **Virtual machines** → your Studio VM → **Overview**.
2. Note these three values:
   - **Subscription ID**
   - **Resource group** name
   - **VM name** (exactly as shown)

### A2. Give the VM a static public IP (needed so live.pureheartevents.com.au keeps pointing at it)
1. VM → **Networking** → **Network settings** → click the **Public IP address** → **Configuration**.
2. Set **Assignment** to **Static** → **Save**. This costs about US$4 a month.
3. If the IP changed, update the `live.pureheartevents.com.au` DNS record in Cloudflare to the new address. Skip this if it was
   already static.

### A3. Create the app registration (the identity the control page uses)
1. Go to **Microsoft Entra ID** → **App registrations** → **New registration**.
2. Name it `eventstudio-control`. Under **Supported account types**, choose **Single tenant**. Leave the Redirect URI
   empty. Click **Register**.
3. On its **Overview** page, note:
   - **Application (client) ID**
   - **Directory (tenant) ID**
4. Go to **Certificates & secrets** → **Client secrets** → **New client secret**.
   - Description: `control page`. Expires: **24 months**.
   - Click **Add**, then copy the **Value** at once. It is shown only once.
   - This is the **client secret**. Put a reminder in your calendar a few weeks before it expires.

### A4. Create a custom role that can only read, start and deallocate a VM
1. Go to your **Resource group** → **Access control (IAM)** → **Add** → **Add custom role**.
2. **Basics:**
   - Name: `EventStudio VM power`
   - Baseline: **Start from scratch**
3. Skip the **Permissions** tab. Go to the **JSON** tab → **Edit**. Replace the `"actions": []` line inside
   `permissions` with:
   ```json
   "actions": [
     "Microsoft.Compute/virtualMachines/read",
     "Microsoft.Compute/virtualMachines/instanceView/read",
     "Microsoft.Compute/virtualMachines/start/action",
     "Microsoft.Compute/virtualMachines/deallocate/action"
   ],
   ```
4. Click **Save**, then **Review + create** → **Create**. The role can take a few minutes to appear.

### A5. Give the app that role on the VM only
1. Go to **Virtual machines** → your Studio VM → **Access control (IAM)** → **Add** → **Add role assignment**.
2. **Role:** search for `EventStudio VM power` and select it → **Next**.
3. **Members:** choose **User, group, or service principal** → **Select members** → search `eventstudio-control` →
   **Select**.
4. **Review + assign**.

Grant it on the VM, not on the resource group or subscription, so the key can never touch anything else.

### A6. Azure's daily auto-shutdown: leave it Off (D-103)
VM → **Operations** → **Auto-shutdown** → **Off**. If you turned it on before, turn it off now.

Azure turns the PC off at a fixed time even while an event is live, so an event running late would end for every
guest. The control Worker's **auto-off** (step C6) does the same job safely: it turns the PC off only after an hour
with nothing live and nothing about to start.

The values you now have:

| Name | Where it goes |
|---|---|
| Directory (tenant) ID | Worker variable `AZURE_TENANT_ID` |
| Application (client) ID | Worker variable `AZURE_CLIENT_ID` |
| Client secret **Value** | Worker **secret** `AZURE_CLIENT_SECRET` |
| Subscription ID | Worker variable `AZURE_SUBSCRIPTION_ID` |
| Resource group | Worker variable `AZURE_RESOURCE_GROUP` |
| VM name | Worker variable `AZURE_VM_NAME` |

---

## B. On the Studio PC (Windows, about 5 minutes)

The control page shows **Ready** only once EventStudio is running. After the VM starts, Windows must sign in and open
EventStudio by itself.

1. **Automatic sign-in:**
   - Download **Autologon** from Microsoft Sysinternals (learn.microsoft.com/sysinternals/downloads/autologon).
   - Run it, enter your Windows password, and click **Enable**. The password is stored encrypted.
2. **Start EventStudio at sign-in:**
   - Press Win+R, type `shell:startup`, and press Enter.
   - Right-click inside the folder → **New** → **Shortcut**. Point it at EventStudio. The default location is
     `C:\Program Files\EventStudio\EventStudio.exe`; the Start menu entry → **Open file location** shows where it is.
3. Optional: turn off the lock screen after sleep. Settings → Accounts → Sign-in options → "If you've been away" →
   **Never**.

Test it: restart the VM from the Azure portal. After about 2 minutes, EventStudio should be open when you connect
with Remote Desktop.

---

## C. Cloudflare (creates new things only)

1. **KV namespace:**
   - Go to Storage & Databases → **KV** → **Create**.
   - Name it `eventstudio-control`.
2. **Worker:**
   - Go to Workers & Pages → **Create** → **Worker**.
   - Name it `eventstudio-control`, then click **Deploy**.
   - Click **Edit code**, replace everything with `tools/cloudflare/control-worker.js`, and click **Deploy**.
3. **Bindings and variables:** open the Worker → **Settings**.
   - **Bindings** → Add → **KV namespace**: variable name `CONTROL`, namespace `eventstudio-control`.
   - **Variables and Secrets** → Add, type **Text**, one each:
     - `AZURE_TENANT_ID`
     - `AZURE_CLIENT_ID`
     - `AZURE_SUBSCRIPTION_ID`
     - `AZURE_RESOURCE_GROUP`
     - `AZURE_VM_NAME`
     - `STUDIO_URL` = `https://live.pureheartevents.com.au`
   - **Variables and Secrets** → Add, type **Secret**:
     - `AZURE_CLIENT_SECRET`: the client secret Value from A3.
     - `CONTROL_KEY`: from EventStudio, step D2.
4. **Address:**
   - Go to Worker → **Settings** → **Domains & Routes** → Add → **Custom domain**.
   - Enter `livesetup.pureheartevents.com.au`.
   - Cloudflare creates the DNS record and certificate. This is a new name; nothing that already exists changes.
5. Optional, for a second lock: go to Zero Trust → **Access** → Applications → add a self-hosted app for
   `livesetup.pureheartevents.com.au`, with a policy that allows only your email (email one-time code).
   - The PIN still applies inside it.
   - EventStudio's **Set PIN** and **Test** then need the Access app to bypass `/api/pin` and `/api/check`. Leave
     this out unless you want it.
6. **Auto-off (D-103), so a forgotten PC doesn't keep costing money:**
   - Worker → **Settings** → **Trigger Events** (or **Triggers**) → Add → **Cron Triggers** → `*/15 * * * *`
     (every 15 minutes) → Add.
   - Every 15 minutes the Worker checks the PC. It turns it off only once it has been idle for an hour:
     - **Not idle:** an event is live or paused, or one is due to start within 2 hours, or is planned to be running
       now (its start time plus its length), or a phone camera is connected (a rehearsal or camera test), or the
       control page was open in the last 30 minutes (D-105). Any such check starts the hour over.
     - **Idle:** nothing of the above, or EventStudio is not open.
   - Optional variable `AUTO_OFF_MINUTES` (type **Text**): how long idle before turning off, default `60`. `0` turns
     auto-off off.
   - It needs EventStudio 0.18.4 or later on the PC. An older one doesn't send the next event's start time, so while
     it is open auto-off leaves the PC on; it then turns the PC off only once EventStudio has been closed for an hour.

---

## D. EventStudio (on the PC)

1. Open Settings → **Control page**.
   - Address: `https://eventstudio-control.eventspureheart.workers.dev` (the Worker's own address). Not
     `livesetup.pureheartevents.com.au`: Bot Fight Mode on a domain blocks EventStudio's calls with "403" (D-091), and
     the workers.dev address keeps working whatever the domain's settings (D-094).
     Phones still use `livesetup.pureheartevents.com.au`.
   - Click **Save settings**.
2. Click **Copy control key**. Paste it as the Worker's `CONTROL_KEY` secret (C3).
3. Click **Test**. It should say "✅ The control page has the same key as this PC".
4. Type a 6–8 digit PIN → **Set PIN**.
5. On your phone, open `https://livesetup.pureheartevents.com.au`.
   - Sign in with the PIN.
   - Share → **Add to Home Screen**, so it opens like an app.

**Forgot the PIN, or think someone saw it?** In EventStudio, Settings → Control page → **Set PIN** with a new one.
Every phone is signed out. If the PC is off, turn it on from the Azure portal first.

**Change the control key:** click **Make a new key**, then paste it as `CONTROL_KEY` on the Worker.

---

## What the page does

| Shows | Meaning |
|---|---|
| Off | The VM is deallocated, so no compute cost |
| Turning on… | Azure is starting the VM (1–2 minutes) |
| Studio starting… | Windows is up; waiting for EventStudio to answer at live.pureheartevents.com.au |
| Ready | EventStudio is open and running. The **Events** tab works |
| Turning off… | Azure is releasing the VM |

**Turn off while an event is live:** the page names the event and asks again ("Turn off anyway"). The Worker also
refuses to turn the PC off while an event is live unless you confirm.

**Auto-off:** the Worker turns the PC off after an hour with nothing live, nothing starting within 2 hours, no phone
camera connected and this page not open (C6). Keep the page open while you rehearse to keep the PC on.
Guest links and replay pages are served by the PC, so they don't open while it is off (D-105).
Workers → `eventstudio-control` → **Logs** shows "auto-off: the PC was idle for … min; turning it off" when it does.
