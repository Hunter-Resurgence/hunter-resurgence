// The in-game missions page's box "Only this reserve" (#2221, docs/server.md#only-this-reserve): the account's choice, the reserve of its open hunt, and what the page's script needs to show the box.
using System.Text;

namespace Resurgence.Server;

static class ReserveBox
{
    /// <summary>The page's write, and the key it posts and `Mission/missions` answers with; the account's choice is stored under it in `mission_prefs`.</summary>
    public const string Call = "update_only_this_reserve", Pref = "only_this_reserve";

    const string LabelKey = "hr_ui_only_this_reserve";

    // The missions page's script (`client.js`): the box is made with the reserve filter's own block, the current hunt's reserve is the filter of the page's first rendering, and while the box is ticked
    // a mission or pack with no reserve of its own (done on any) passes the reserve filter. `window.hrOnly` is that reserve's id while the box is ticked in a hunt, else null; with a reply that
    // has no `only_this_reserve` there is no box and the filter is the page's own.
    static readonly string Box = """
        hrBox:function(){var d=this.options.hr,f=this.filters,m=this.reserve_map,s=c("#reserves-multiselect");if(!d||"boolean"!=typeof d.only_this_reserve)return;
        var id=null==d.hunt_reserve?null:String(d.hunt_reserve),view=this;function has(){null!==id&&!s.find('option[value="'+id+'"]').length&&s.append(c("<option>").val(id).text(m[id]))}
        window.hrOnly&&(has(),this.hrShown||(f.reserve=[window.hrOnly])),this.hrShown=!0,f.reserve.length&&s.val(f.reserve);
        var b=c('<input type="checkbox" id="hr-only-reserve">').prop("checked",d.only_this_reserve);
        s.parent().css("flex-wrap","wrap").append(c('<div class="hr-only-reserve">').css({width:"100%",marginTop:"6px",display:"flex",alignItems:"center"}).append(b.css("margin",0),c('<label for="hr-only-reserve">').css({width:"auto",margin:"0 0 0 6px",cursor:"pointer"}).text(v("hr_ui_only_this_reserve"))));
        b.on("change",function(){var on=this.checked;d.only_this_reserve=on;
        r.v1("POST","/v1/mission/update_only_this_reserve",{only_this_reserve:on},{authMode:"required"}).catch(function(x){console.warn(x)});
        if(null===id)return;window.hrOnly=on?id:null,f.reserve=on?[id]:[],has(),s.val(f.reserve),s.multiselect("rebuild"),p.execute("applyFilters",f,view.previous_block_id)})},
        """.ReplaceLineEndings("");

    static (string, string) AnyReserve(string filters) =>
        ($"0<{filters}.reserve.length&&!{filters}.reserve.some(", $"0<{filters}.reserve.length&&!(window.hrOnly&&!t.reserves.length)&&!{filters}.reserve.some(");

    /// <summary>The script's edits, made together or not at all.</summary>
    public static readonly (string From, string To)[] Edits =
        [AnyReserve("i"), AnyReserve("n"),  // the mission lists' filter and the mission packs'
         // the first rendering; `block_id`, else unset until a filter is applied, makes the favourites' redraws (a star, "hide completed") keep the filter
         ("a.missionFilterRegion.show(new D({filter_data:o})),",
          "window.hrOnly=!0===this.missionsData.only_this_reserve&&null!=this.missionsData.hunt_reserve?String(this.missionsData.hunt_reserve):null,window.hrOnly&&(this.filters.reserve=[window.hrOnly],this.block_id=\"all\"),a.missionFilterRegion.show(new D({filter_data:o,hr:this.missionsData})),"),
         // another "Filter in" block empties the filters: the hunt's reserve is chosen again there
         ("this.filters.reserve=[],", "this.filters.reserve=window.hrOnly?[window.hrOnly]:[],"),
         ("onDomRefresh:function(){c(\"#reserves-multiselect\").multiselect({", Box + "onDomRefresh:function(){this.hrBox(),c(\"#reserves-multiselect\").multiselect({")];

    /// <summary>The box's text by the locale script's name; the game's words for a reserve.</summary>
    static readonly Dictionary<string, string> Labels = new()
    {
        ["cs_cz"] = "Jen tato obora", ["da_dk"] = "Kun dette reservat", ["de_de"] = "Nur dieses Revier", ["en_us"] = "Only this reserve", ["es_es"] = "Solo esta reserva",
        ["fi_fi"] = "Vain tämä alue", ["fr_fr"] = "Seulement cette réserve", ["hu_hu"] = "Csak ez a vadászterület", ["it_it"] = "Solo questa riserva", ["nb_no"] = "Kun dette jaktreservatet",
        ["nl_nl"] = "Alleen dit gebied", ["pl_pl"] = "Tylko ten rezerwat", ["pt_br"] = "Somente esta reserva", ["pt_pt"] = "Apenas esta reserva", ["ro_ro"] = "Doar această rezervaţie",
        ["ru_ru"] = "Только это охотугодье", ["sl_si"] = "Samo ta rezervat", ["sv_se"] = "Bara det här jaktområdet", ["tr_tr"] = "Yalnızca bu rezerv",
    };

    /// <summary>Appends the box's text in <paramref name="code"/>'s language (else English) to the entries a locale script gets (<paramref name="add"/>), unless it has one (the operator's page texts).</summary>
    public static void Label(string code, string script, StringBuilder add)
    {
        if (script.Contains($"\"{LabelKey}\"", StringComparison.Ordinal)) return;
        add.Append('"').Append(LabelKey).Append("\": \"");
        foreach (var c in Labels.GetValueOrDefault(code, Labels["en_us"]))
            if (c < 127) add.Append(c);
            else add.Append($"\\u{(int)c:x4}");  // as a JavaScript escape: the script is Latin-1 bytes
        add.Append("\",");
    }
}

public sealed partial class State
{
    /// <summary>Whether the account's box is ticked; false too for an account with no mission rows yet.</summary>
    internal static bool OnlyReserveTicked(Db con) =>
        con.Scalar($"SELECT json_extract(body, '$.{ReserveBox.Pref}') FROM mission_prefs WHERE account_id = $a AND json_valid(body)") is 1L;

    /// <summary>Ticks the box again after a restore made the account's mission rows anew: a backup holds no such switch.</summary>
    internal static void TickOnlyReserve(Db con) => SetPref(con, ReserveBox.Pref, 1);
    /// <summary>The reserve of the account's open hunt (a guest's is the host's: the join opens it there); null outside a hunt.</summary>
    static long? HuntReserve(Db con) =>
        con.Rows("SELECT reserve FROM expeditions WHERE account_id = $a AND end_ts IS NULL ORDER BY id DESC LIMIT 1").FirstOrDefault()?[0] is long reserve ? reserve : null;
}
