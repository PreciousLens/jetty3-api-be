namespace Jetty3.Api.Services;

/// <summary>The Jetty 3 dry-run checklist as issued (J3_Dry_Run_Checklist.xlsx, basis NFF-PRO-3400-702 Jetty 3 Testing Strategy).
/// Loaded once into the dryRunChecks collection the first time the Dry Run tab is opened for Jetty 3.
/// Owners are position codes; NPO/24–28 were merged into NPO/23, and the contractor (CTR) checks are updated by NPO/23.</summary>
public static class DryRunSeed
{
    public record Row(string Ref, string Section, string Title, string Criteria, string Owner, string Delegate);
    public static readonly Row[] Jetty3 =
    {
        new("A01", "pre", @"Function Test Capstans on all mooring and breasting dolphins", @"Start / stop, heave / veer (forward / reverse) from local controls; E-stop and motor overload protection work; starting and working line pull and line speed per vendor datasheet", "NST/1", ""),
        new("A02", "pre", @"Function Test Quick-release hooks (QRH)", @"Every hook releases in all modes: local manual, local powered and remote from FAR (single and group release)
Hook resets and re-latches; load cells zeroed and reading within vendor tolerance; high-load alarms at set points", "NST/1", ""),
        new("A03", "pre", @"Check Mooring accessories", @"All mooring accessories, including mooring lines and messenger lines inspected, tested and available for use", "NST/1", ""),
        new("A04", "pre", @"Check Marine navigation lanterns", @"All lanterns lit with correct colour and flash character per IALA / Harbour Master requirement; 
Photocell dusk-dawn switching works, Lantern failure alarm to FAR (if fitted)", "NPO/23", ""),
        new("A05", "pre", @"Check Fire protection at ship / shore interface", @"International shore fire connection compatible; Jetty fire monitors reach ship manifold area; Ship side Manifold water curtain ready", "NPO/23", ""),
        new("A06", "pre", @"Communication Checks: UHF / VHF hand-held radios, jetty telephones, PAGA, Carry-on-Board Laptop", @"Clear two-way radio comms between FAR, jetty head, loading platform, gangway and mooring / breasting dolphins with no dead spots; primary and back-up channels allocated; PA / GA audible in all jetty areas", "NPO/23", ""),
        new("A07", "pre", @"Check Weather station", @"Wind, current, wave and tide displayed in FAR and at large Display on Dolphin; 
berthing, stop-loading and arm-disconnect limits configured & alarming", "NPO/23", ""),
        new("A08", "pre", @"CCTV coverage checks", @"Manifold, loading arms, gangway and mooring / breasting dolphins visible in FAR & Guard House, day and night", "NPO/23", ""),
        new("A09", "pre", @"Berthing Aid System (DAS) laser sensors -(During Approach to Jetty 3)", @"Each laser returns correct distance against a known reference target within vendor tolerance; no fault alarms in FAR", "NPO/23", ""),
        new("A10", "pre", @"Ops Pre-Loading Checklist", @"Checklist clear and addequately followed-through", "NPO/23", ""),
        new("A11", "pre", @"Access Control FAR", @"Only Authorized Staff able to badge and access the FAR", "NPO/23", ""),
        new("A12", "pre", @"Access control (ISPS) at gangway and jetty", @"Gangway watch and jetty access control in place and working", "NPO/23", ""),
        new("A13", "pre", @"HMI's Login & Password", @"Authorized staff (Operators & Marine) have access and login details for the following: CCTV Computer, Trelleborg Computer, PMS computer, SGS & DCS Screens, NLG Computer", "NPO/23", ""),
        new("A14", "pre", @"Handover Equipment", @"1. SSL Adapter
2. Power Reel for ESL
3. Carry-on-Laptop
4. MLA Reassembly Tools (Hand Pump, Temp ERC reassmbly cylinder (16"" and 10"")", "NPO/23", ""),
        new("A15", "pre", @"Handover Physical Keys", @"All keys retrieved from Contractor and entered into CPY key tracker
   1. Swivel Purge Box Key (on side of the Riser of the Loading Arm)
   2. Selector Valve Assembly/ Solenoid Cabinet  Key (on side of the Riser of the Loading Arm)
   3. HPU & Accumulator Cabinet Key at Jetty Deck
   4. FAR Door Keys
   5. Kanon Cabinet
   6. Marshalling Cabinets", "NPO/23", ""),
        new("B01", "dry", @"Ship/Shore Safety Checklist and pre-transfer meeting rehearsed with ship", @"J3 checklist completed in full with ship staff; emergency signals, stop / shutdown procedures and primary / back-up comms agreed; gaps in J3 port documentation recorded", "NSM/21", ""),
        new("B02", "dry", @"Ship-shore radio communications during approach and mooring", @"Channels agreed in pre-arrival exchange; clear two-way VHF / UHF comms bridge - Pilot - FAR - mooring gangs throughout approach, berthing and mooring; back-up channel proven. Once alongside: ship VHF / AIS on low power, MF/HF isolated, radar off while arms connected", "NSM/21", ""),
        new("B03", "dry", @"Marine navigation lanterns - verify from vessel bridge during approach", @"All J3 lanterns visible from bridge at approach range; correct colour and flash character; no confusion with jetty floodlighting or J1/J2 marks (Pilot / Master confirmation)", "NSM/21", ""),
        new("B04", "dry", @"Berthing Aid System (DAS) lasers - live vessel approach", @"Bow and stern lasers acquire hull at the design detection range and track continuously to all-fast without dropouts; distance, approach velocity and angle calculated and shown in FAR; over-velocity alarm works; values agree with pilot PPU / ship reference", "NSM/21", ""),
        new("B05", "dry", @"Berthing Aid System (DAS) display board - min. requirements", @"Min. requirements: (1) legible from vessel bridge wing and by Pilot from approach to all-fast, day and night; (2) shows bow and stern distance (m) and approach velocity (cm/s); (3) colour change (green / amber / red) at berthing-velocity limits; (4) values match FAR display; (5) brightness adjustable, no glare to bridge team", "NSM/21", ""),
        new("B06", "dry", @"Jetty lighting - night mooring and cargo-area operations", @"Illumination adequate for mooring lines, hooks, fender / hull contact area, gangway landing and manifold; floodlights aimed to avoid dazzling bridge team or masking navigation lanterns; emergency lighting available at escape routes", "NSM/21", ""),
        new("B07", "dry", @"Pilot and tug-assisted approach and berthing per agreed plan", @"Berthing within approach-velocity and angle limits; tugs made fast / let go per plan; no fender over-compression; manoeuvre debriefed with Pilot and Master", "NST/1", ""),
        new("B08", "dry", @"Berth vessel - fender system suitability", @"Fenders and piles suitable for standard LNG Carrier; no damage", "NST/1", ""),
        new("B09", "dry", @"Mooring: heave lines with capstans onto quick-release hooks per mooring plan", @"All lines heaved with capstans within rated pull; every line on its designated hook, hooks closed and locked; pre-tension balanced; line loads displayed in FAR and on ship (via SSL); high-load alarms functional", "NST/1", ""),
        new("B10", "dry", @"Jetty lighting survey on Gangway", @"Lux levels gangway is within acceptable limits (Ref applicable ITRs)", "CTR", "NPO/23"),
        new("B11", "dry", @"Ship Position Monitoring System (vessel alongside)", @"Vessel position and drift (surge / sway) displayed in FAR
Alarm thresholds consistent with loading-arm envelope pre-alarm / ESD-1 / ESD-2 limits", "NPO/23", ""),
        new("B12", "dry", @"Connect Gangway", @"Gangway successfully landed on the Ship, Gangway follows vessel in freewheel; ECS lifts gangway clear", "NPO/23", ""),
        new("B13", "dry", @"Jib Crane: transfer example load ship to shore", @"Load transferred within SWL; crane controls functional", "NPO/23", ""),
        new("B14", "dry", @"Connect Fibre Optic SSL", @"Comms healthy (no link to ship ESD expected)", "NPO/23", ""),
        new("B15", "dry", @"Test SSL Telephone Hotlines", @"Hotline telephones (ship CCR - FAR / jetty) clear both ways; mooring load and DAS data received on ship (if fitted)", "NPO/23", ""),
        new("B16", "dry", @"Iniate ESD-1 via Fibre Optic SSL with OOS (034HBS-979)", @"ESD signals both directions; OOS behaves as designed", "NPO/23", ""),
        new("B17", "dry", @"Connect Electrical SSL with manual adapter", @"Comms healthy (no link to ship ESD expected)", "NPO/23", ""),
        new("B18", "dry", @"Connect Electrical SSL with direct connectors", @"Comms healthy (no link to ship ESD expected)", "NPO/23", ""),
        new("B19", "dry", @"Test SSL Telephone Hotlines", @"Hotline telephones (ship CCR - FAR / jetty) clear both ways; mooring load and DAS data received on ship (if fitted)", "NPO/23", ""),
        new("B20", "dry", @"Iniate ESD-1 via Electrical SSL with OOS (034HBS-979)", @"ESD signals both directions; OOS behaves as designed", "NPO/23", ""),
        new("B21", "dry", @"Insulating flange on loading arms", @"Insulation resistance measured and recorded; not below ISGOTT / design minimum", "NPO/23", ""),
        new("B22", "dry", @"Connect 4 Loading Arms", @"Connected arms in freewheel follow vessel motion with no alarms", "NPO/23", ""),
        new("B23", "dry", @"N2 pressurization and purge on the 4 loading arms", @"Procedure works as written; arms leak-tight on N2; O2 below site limit", "NPO/23", ""),
        new("B24", "dry", @"Insert PERC Pin to Armed Position", @"", "NPO/23", ""),
        new("B25", "dry", @"Fully arm 4 loading arms", @"Permission To Load achieved; arm MOVs remain CLOSED", "NPO/23", ""),
        new("B26", "dry", @"Retract PERC pins to ""Test Position"" on all 4 arms", @"All 4 confirmed in Test position on LCP", "NPO/23", ""),
        new("B27", "dry", @"Initiate ESD-II (Local Button)", @"DBVs close; ERCs do NOT open (No ESD-1 propagating to J1 & J2 due to current interfar override).", "NPO/23", ""),
        new("B28", "dry", @"Reset ESD-II", @"All 3 jetties reset; no standing trips", "NPO/23", ""),
        new("B29", "dry", @"Insert PERC pin to ""Working Position"" on only one arm (Z-3411)", @"Arm fully armed", "NPO/23", ""),
        new("B30", "dry", @"Initiate ESD-2 (from CCR)", @"All DBVs close; ERCs Open on only one Arm (Z-3411) and Z-3411 Retracts towards Shore", "NPO/23", ""),
        new("B31", "dry", @"Reset ESD-2 in SGS", @"ESD Alarm Clears", "NPO/23", ""),
        new("B32", "dry", @"Reset ESD-2 at LCP for each of the 3 connected Arms (Z-3412, Z-3413 and Z-3414)", @"All 3 Arms return to free-wheel", "NPO/23", ""),
        new("B33", "dry", @"Drain Disconnected-arm using draining procedure", @"Procedure workable; gaps recorded", "NPO/23", ""),
        new("B34", "dry", @"Re-assemble disconnected arm (Z-3411)", @"ERC re-assembled and leak tested; duration recorded", "CTR", "NPO/23"),
        new("B35", "dry", @"Disconnect all 4 Loading Arms", @"All 4 Arms", "NPO/23", ""),
        new("B36", "dry", @"Disconnect and Retrieve SSL", @"", "NPO/23", ""),
        new("B37", "dry", @"Disconnect and Retrieve Gangway", @"", "NPO/23", ""),
        new("B38", "dry", @"Uberthing: QRH Release, tug-assisted departure to Jetty 1 or 2", @"All hooks release on remote command from FAR (group release); lines recovered clear of water / propellers; gangway stowed; J3 left safe and reset", "NPO/23", ""),
        new("B39", "dry", @"Connect SSL umbilical - cross over and connect to ship's SSL connection box, Initiate ESD-1", @"Umbilical transferred to ship (messenger line / crane per procedure) without damage or over-tension; correct connector type mates (fibre-optic / Pyle-National / Miyaki as applicable); cable routed clear of gangway and arm envelopes with slack for ranging; connection confirmed by ship and FAR", "NPO/23", ""),
        new("B40", "dry", @"Joint ship / shore emergency drill", @"Combined scenario (e.g. manifold fire - ESD - jetty evacuation) executed; escape routes, life-saving equipment and muster confirmed; lessons recorded", "NPO/23", ""),
        new("B41", "dry", @"Mooring Hook Quick Release panel", @"Key Box  to be relocated to controled area - to be managed as a punch", "NPO/23", ""),
        new("B42", "dry", @"Verify Impact of Tetra Radio Not completed - GB", @"", "NPO/23", ""),
    };
}
