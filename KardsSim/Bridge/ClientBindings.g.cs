namespace KardsSim.Bridge;

// Derived from IsLocatedInHand(self) calls in the 1.61 event graphs.
internal static class ClientBindings
{
    internal static readonly HashSet<string> HandObservers = new(StringComparer.Ordinal)
    {
        "card_event_claim_objective",
        "card_event_cross_of_lorraine",
        "card_event_daring_strike",
        "card_event_exposed",
        "card_event_for_precision_bombing",
        "card_event_go_time",
        "card_event_guerilla_warfare_school",
        "card_event_gunboat_hit",
        "card_event_gunboat_run",
        "card_event_home_defense",
        "card_event_honorifics",
        "card_event_naval_bombardment",
        "card_event_red_sea_flotilla",
        "card_event_screening_force",
        "card_event_sea_patrol",
        "card_event_shinyo_motorboats",
        "card_event_special_reinforcements",
        "card_event_surprise_engagement",
        "card_unit_122nd_korsun",
        "card_unit_13e_dragons",
        "card_unit_34th_guards",
        "card_unit_35th_rifles",
        "card_unit_39th_bologna",
        "card_unit_4th_guards_rifles",
        "card_unit_a20_soviet",
        "card_unit_b_24_d",
        "card_unit_ilyushin_10",
        "card_unit_ki_61_tony",
        "card_unit_kv_85",
        "card_unit_mig_3",
        "card_unit_panzer_35t_commander",
        "card_unit_short_wellington",
        "card_unit_sturm_brigade_rhodos",
        "card_unit_t_34eot",
        "card_unit_t_70eot",
        "card_unit_the_pompadours",
    };
}
