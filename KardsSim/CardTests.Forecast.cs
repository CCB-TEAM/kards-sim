using KardsSim.Core;
using KardsSim.Engine;

namespace KardsSim;

public static partial class CardTests
{
    private static void ForecastRegression()
    {
        const string U = "card_unit_", E = "card_event_";
        const string kent = U+"royal_west_kents", light = U+"light_infantry", guard = U+"55th_rifles",
            rifle = U+"89th_infantry", spit = U+"usaaf_spitfire_mk_v", blast=E+"blast";
        const Side self=Side.Left, foe=Side.Right;
        var g=Scenario();
        PlayerState P()=>g.S.Left;
        PlayerState Q()=>g.S.Right;
        Card CardInHand(string id, Side side=self) => PlaceInHand(g,side,CardDb.Get(id));
        Card Unit(string id=light, Side side=self, bool front=false) => front
            ? PlaceInFrontline(g,side,CardDb.Get(id)) : PlaceInSupport(g,side,CardDb.Get(id));
        bool PlayId(string id, Card target=null, int? choice=null, bool hq=false)
        {
            var c=g.S.Player(g.S.Current).Hand.FirstOrDefault(x=>x.Id==id)??CardInHand(id,g.S.Current);
            var a=g.LegalActions().FirstOrDefault(x=>x.SourceId==c.InstanceId && x.Type==ActionType.PlayCard &&
                (target==null || x.TargetId==target.InstanceId) && (choice==null || x.ChoiceIndex==choice) &&
                (!hq || x.TargetId==0));
            return a!=null && g.Apply(a);
        }
        bool Choose(int index)=>g.Apply(g.LegalActions().FirstOrDefault(x=>x.Type==ActionType.ChooseCard && x.HandIndex==index));
        bool End()=>g.Apply(new(){Type=ActionType.EndTurn});
        void Probe(string label, Func<bool> test)
        {
            g=Scenario();
            string Dump(PlayerState p)=>$"{p.Side} {p.Hq}HP {p.Kredits}/{p.KreditSlots}K 手牌 {p.Hand.Count} 库 {p.Deck.Count} "+
                string.Join(",",g.S.UnitsOnBoard(p.Side).Select(c=>$"{c.Id}={c.TotalAttack}/{c.TotalDefense}/{c.TotalOperationCost}"));
            try
            {
                bool ok=test() && g.Unhandled.Count==0 && g.Host.Unhandled.Count==0 && UniqueZones(g);
                Check(label,ok,ok?"":Dump(P())+" "+Dump(Q())+" "+g.Pending+" "+
                    string.Join(",",g.Unhandled.Concat(g.Host.Unhandled.Keys)));
            }
            catch(Exception ex) { Check(label,false,ex.Message); }
        }

        Probe("前线被占时，后排炮兵和战斗机仍能打对方总部及支援线",()=>{
            var gun=Unit(U+"stz_5_katyusha");var air=Unit(spit);var inf=Unit();
            var front=Unit(light,foe,true);var back=Unit(light,foe);
            g.RefreshAllLocations();
            bool CanReach(Card c) => new[]{front.InstanceId,back.InstanceId,0}.All(g.AttackTargetsFor(c).Contains);
            return CanReach(gun) && CanReach(air) && g.AttackTargetsFor(inf).SequenceEqual([front.InstanceId])
                && !g.CanMoveToFrontline(inf) && g.Apply(new(){Type=ActionType.Attack,SourceId=gun.InstanceId,TargetId=0})
                && Q().Hq<20;
        });
        Probe("相邻守护保护总部，炮兵及轰炸机绕过守护，战斗机仍受限",()=>{
            var gun=Unit(U+"stz_5_katyusha");var air=Unit(spit);var b=Unit(U+"b_29_super_fortress");
            Unit(kent,foe);var back=Unit(light,foe);g.RefreshAllLocations();
            bool Covers(Card c) => g.AttackTargetsFor(c).Contains(0) && g.AttackTargetsFor(c).Contains(back.InstanceId);
            return g.HqIsGuarded(self) && !g.ClientCanAttackHq(air) && !g.AttackTargetsFor(air).Contains(back.InstanceId)
                && Covers(gun) && Covers(b);
        });
        Probe("战斗机只拦截同排的轰炸，不能拦截炮兵",()=>{
            var b=Unit(U+"b_29_super_fortress");var gun=Unit(U+"stz_5_katyusha");
            var f=Unit(spit,foe);var back=Unit(light,foe);var front=Unit(light,foe,true);
            g.RefreshAllLocations();var targets=g.AttackTargetsFor(b);
            return !targets.Contains(0) && !targets.Contains(back.InstanceId) && targets.Contains(f.InstanceId)
                && targets.Contains(front.InstanceId) && g.AttackTargetsFor(gun).Contains(0);
        });
        Probe("守护只覆盖相邻格，不能隔着总部掩护另一侧的单位",()=>{
            var air=Unit(spit);var x=Unit(light,foe);var wall=Unit(kent,foe);
            Q().HqIndex=1;g.RefreshAllLocations();
            bool first=g.HqIsGuarded(self) && !x.IsBeingGuarded && g.AttackTargetsFor(air).Contains(x.InstanceId);
            Q().HqIndex=0;g.RefreshAllLocations();
            return first && !g.HqIsGuarded(self) && x.IsBeingGuarded &&
                g.AttackTargetsFor(air).Contains(0) && g.AttackTargetsFor(air).Contains(wall.InstanceId);
        });
        Probe("前线相邻守护保护非守护单位",()=>{
            var inf=Unit();var x=Unit(light,foe,true);var wall=Unit(kent,foe,true);
            g.RefreshAllLocations();
            return x.IsBeingGuarded && g.AttackTargetsFor(inf).SequenceEqual([wall.InstanceId]);
        });
        Probe("守护在总部左侧部署后进军，位置无重叠，不能自行撤回",()=>{
            g.OfferPlacement=true;
            var back=Unit();var wall=CardInHand(kent);
            g.RefreshAllLocations();
            var opts=g.LegalActions().Where(m=>m.SourceId==wall.InstanceId).ToArray();
            if(!opts.Select(m=>m.Placement).Order().SequenceEqual([-1,0,1]) ||
                !g.Apply(opts.Single(m=>m.Placement==0)))return false;
            bool guarded=wall.LocationNumber==0 && P().HqIndex==1 && back.LocationNumber==2 &&
                g.HqIsGuarded(foe) && !back.IsBeingGuarded;
            return guarded && g.Apply(new(){Type=ActionType.MoveToFrontline,SourceId=wall.InstanceId}) &&
                !g.HqIsGuarded(foe) && P().HqIndex==0 && back.LocationNumber==1 &&
                !g.Apply(new(){Type=ActionType.MoveToSupport,SourceId=wall.InstanceId});
        });
        Probe("插入前线中间后重排行号，错误位置拒绝且不扣费",()=>{
            g.OfferPlacement=true;var left=Unit(light,self,true);var right=Unit(light,self,true);var u=Unit();
            var c=CardInHand(kent);int before=P().Kredits;
            if(g.Apply(new(){Type=ActionType.MoveToFrontline,SourceId=u.InstanceId,Placement=2}) ||
               g.Apply(new(){Type=ActionType.PlayCard,SourceId=c.InstanceId,HandIndex=0,Placement=2}) ||
               g.Apply(new(){Type=ActionType.EndTurn,Placement=0}) || before!=P().Kredits)return false;
            return g.Apply(new(){Type=ActionType.MoveToFrontline,SourceId=u.InstanceId,Placement=1}) &&
                g.S.Frontline.SequenceEqual([left,u,right]) && u.LocationNumber==1;
        });
        Probe("支援线满四个仍能出指令，撤退回手，前线可容纳五个",()=>{
            for(int i=0;i<4;i++)Unit();
            var c=CardInHand(kent);var x=Unit(light,self,true);
            for(int i=0;i<4;i++)Unit(light,self,true);
            g.RefreshAllLocations();
            return !g.HasRoomFor(c) && g.S.Frontline.Count==5 && g.Muster(self,light,front:true)==null &&
                g.LegalActions().All(m=>m.SourceId!=c.InstanceId) && PlayId(E+"rain2_deluge") &&
                g.ApplyEffectDrivenLocationChange(x,5) && x.Loc==Loc.Hand && P().Board.Count==4;
        });
        Probe("烟幕单位进军或攻击后失去烟幕",()=>{
            var a=Unit();var b=Unit(spit);a.Keywords|=Kw.Smokescreen;b.Keywords|=Kw.Smokescreen;
            return g.Apply(new(){Type=ActionType.MoveToFrontline,SourceId=a.InstanceId}) && !a.Has(Kw.Smokescreen) &&
                g.Apply(new(){Type=ActionType.Attack,SourceId=b.InstanceId,TargetId=0}) && !b.Has(Kw.Smokescreen);
        });
        Probe("伏击只拦截本回合的首次攻击",()=>{
            var a=Unit();var b=Unit();var enemy=Unit(light,foe,true);
            enemy.Keywords=Kw.Ambush;enemy.Defense=enemy.MaxDefense=4;enemy.Attack=3;
            g.RefreshAllLocations();
            bool Attack(Card c)=>g.Apply(new(){Type=ActionType.Attack,SourceId=c.InstanceId,TargetId=enemy.InstanceId});
            return Attack(a) && enemy.Defense==4 && a.Destroyed && Attack(b) && enemy.Defense==3 && b.Destroyed;
        });

        Probe("标准弹药仅使己方手牌与牌库中的单位减费，费用下限为零",()=>{
            var u=CardInHand(kent);var order=CardInHand(E+"victory_banners"); var opponent=CardInHand(kent,foe);
            var inPlay=Unit(kent);var deck=P().Deck[0];var enemyDeck=Q().Deck[0];
            return PlayId(E+"standard_ammo") && u.KreditCost==3 && u.TotalOperationCost==0 &&
                deck.KreditCost==deck.Def.Kredits-1 && deck.TotalOperationCost==Math.Max(0,deck.Def.OperationCost-1) &&
                inPlay.KreditCost==4 && order.KreditCost==7 && opponent.KreditCost==4 && enemyDeck.KreditCost==enemyDeck.Def.Kredits;
        });
        Probe("皇家西肯特郡团光环可叠加，移除时不抹去固有闪击",()=>{
            var u=Unit(guard);var other=Unit(guard,foe);var k1=g.Muster(self,kent);var k2=g.Muster(self,kent);
            if(u.TotalAttack!=7 || !u.Has(Kw.Blitz) || k1.TotalAttack!=6 || other.TotalAttack!=3)return false;
            g.DestroyCard(k2);
            if(u.TotalAttack!=5 || !u.Has(Kw.Blitz) || k1.TotalAttack!=4 || !k1.Has(Kw.Blitz))return false;
            g.DestroyCard(k1);return u.TotalAttack==3 && !u.Has(Kw.Blitz);
        });
        Probe("胜利旗帜按目标所属方转换两排，不复制受伤、行动折扣或部署",()=>{
            var k=Unit(kent,foe,true);k.Defense=1;k.OperationCost=0;k.MovedThisTurn=true;
            var us=Unit(guard);Unit(light,foe,true);for(int i=0;i<4;i++)Unit(light,foe);
            if(!PlayId(E+"victory_banners",k))return false;
            return P().Board.Single()==us && g.S.FrontlineOwner==foe && Q().Board.Count==4 && g.S.Frontline.Count==2 &&
                g.S.UnitsOnBoard(foe).All(u=>u.Id==kent && u.TotalAttack==14 && u.TotalDefense==4 && u.TotalOperationCost==1);
        });
        Probe("战略轰炸只伤敌方支援线与总部并减槽",()=>{
            Unit(light,foe);var front=Unit(guard,foe,true);Unit();Q().KreditSlots=7;
            return PlayId(E+"strategic_bombing") && front.TotalDefense==4 && Q().Hq==17 && Q().Board.Count==0 &&
                Q().KreditSlots==6 && P().Board.Count==1;
        });
        Probe("澳新军团精神打全体敌方两点，抽二加二槽",()=>{
            var front=Unit(guard,foe,true);Unit(light,foe);Unit();P().KreditSlots=9;
            return PlayId(E+"anzac_spirit") && Q().Hq==18 && front.TotalDefense==2 &&
                Q().Board.Count==0 && P().Board.Count==1 && P().Hand.Count==2 && P().KreditSlots==11;
        });
        Probe("西非旅优先抽构筑外低费指令，再抽最低费构筑内指令",()=>{
            var deck=string.Join(",",Enumerable.Repeat(E+"victory_banners,"+E+"soviet_military_research,"+E+"five_year_plan",8));
            g=new GameEngine(1208,deck,deck);
            P().Hand.Clear();
            P().Kredits=24;
            var extra=g.S.NewCard(CardDb.Get(blast),self);
            P().Deck.Add(extra);
            return PlayId(U+"2nd_west_africa") && P().Hand.Count==2 && P().Hand[0]==extra &&
                P().Hand[1].FromStartingDeck && P().Hand[1].Id==E+"soviet_military_research";
        });
        Probe("预报两级抉择并在己方下回合抽牌后入手，来源离场不丢失",()=>{
            if(!PlayId(U+"yokosuka_e14y") || g.Pending?.Kind!="Forecast" || !Choose(1) ||
                g.Pending?.Kind!="ForecastCard" || !g.Pending.Options.Select(x=>CardDb.Get(x.Name).Kredits).SequenceEqual(new[]{2,4,6}))return false;
            var id=g.Pending.Options[2].Name;
            if(!id.StartsWith(E+"rain4_") || !Choose(2) || P().Hand.Count!=0)return false;
            g.DestroyCard(P().Board.Single());
            return End() && P().Hand.Count==0 && End() && P().Hand.Count==2 && P().Hand[1].Id==id &&
                End() && End() && P().Hand.Count(c=>c.Id==id)==1;
        });
        Probe("阴云密布双方增防抽牌加槽，多次预报均兑现",()=>{
            var ids=new List<string>();
            foreach(var i in new[]{0,2})
            {
                if(!PlayId(E+"overcast") || !Choose(i) || g.Pending==null)return false;
                ids.Add(g.Pending.Options[i].Name);
                if(!Choose(i))return false;
            }
            return P().Hq==24 && Q().Hq==24 && P().KreditSlots==3 && Q().KreditSlots==2 &&
                P().Hand.Count==2 && Q().Hand.Count==2 && End() && End() && P().Hand.Skip(3).Take(2).Select(c=>c.Id).SequenceEqual(ids);
        });
        Probe("预报不会泄露到另一方手牌，满手时遵守手牌上限",()=>{
            if(!End())return false;
            Q().Kredits=3;
            if(!PlayId(E+"overcast") || !Choose(0) || !Choose(1))return false;
            var stored = Q().Discard.Single(c=>c.Id.StartsWith(E+"sunny3_"));
            while(Q().Hand.Count<8)CardInHand(light,foe);
            var normalDraw = Q().Deck[0];
            return End() && End() && Q().Hand.Count==9 && Q().Hand.Last()==normalDraw &&
                Q().Discard.Count(c=>c.Id==stored.Id && c!=stored)==1 &&
                !P().Hand.Any(c=>c.Id.StartsWith(E+"sunny3_"));
        });
        Probe("44 特混舰队在最左侧伤害三点，其他位置两点",()=>{
            var x=Unit(guard,foe);var y=Unit(guard,foe);
            if(!PlayId(E+"task_force_44",x) || !Choose(0) || !Choose(1))return false;
            CardInHand(light);
            return PlayId(E+"task_force_44",y) && x.TotalDefense==1 && y.TotalDefense==2;
        });
        Probe("水侦用完费用后只预报，所选天气牌留待下回合",()=>{
            P().Kredits=3;
            return PlayId(U+"yokosuka_e14y") && Choose(1) && Choose(0) && P().Kredits==0 &&
                P().Hand.Count==0 && P().Discard.Count(c=>WeatherRules.IsMarker(c.Id) && g.Host.Obj(c).Get("weatherCardChosen").O!=null)==1 && P().Deck.Count==20;
        });
        Probe("预报给同侧先锋营以外的单位各加一次一攻一防",()=>{
            var x=Unit();var y=Unit(U+"2_2nd_pioneers");var t=Unit(light,foe);
            return PlayId(E+"overcast") && Choose(0) && Choose(2) && x.TotalAttack==2 && x.TotalDefense==2 &&
                y.TotalAttack==1 && y.TotalDefense==6 && t.TotalAttack==1;
        });
        Probe("海岸观察员只给己方天气牌减一费且离场恢复",()=>{
            var x=CardInHand(E+"rain2_deluge"); var y=CardInHand(E+"rain2_deluge",foe);
            if(!PlayId(U+"coastwatchers") || !Choose(1) || !Choose(0) || g.PlayCost(x)!=1 || g.PlayCost(y)!=2)return false;
            g.DestroyCard(P().Board.Single());return g.PlayCost(x)==2;
        });
        void W(string suffix, Func<string,bool> test)=>Probe("天气效果 "+suffix,()=>test(E+suffix));
        W("rain2_deluge",id=>PlayId(id) && P().Hq==26 && Q().Hq==20);
        W("rain2_deluge2",id=>{var x=Unit(guard,foe);var y=Unit(guard);return PlayId(id) && x.TotalAttack==2 && y.TotalAttack==3;});
        W("rain2_deluge3",id=>{var x=Unit(guard,foe);return PlayId(id,x) && x.Suppressed && P().Hand.Count==1;});
        W("rain3_torrential_rain",id=>{var x=Unit(guard);var y=Unit(spit);return PlayId(id) && x.TotalDefense==7 && y.TotalDefense==7 && P().Hq==23;});
        W("rain3_torrential_rain2",id=>{var x=Unit(guard,foe);var y=Unit();return PlayId(id) && x.Pinned && !y.Pinned;});
        W("rain3_torrential_rain3",id=>{CardInHand(light);return PlayId(id) && P().Hand.Count==4 && g.Pending?.Options.Count==4 &&
            Choose(0) && P().Hand.Count==3 && !P().Hand.Any(c=>c.Id==light);});
        W("rain4_monsoon_rain",id=>{Unit();Unit(kent);Unit(kent,foe);Unit(light,foe);CardInHand(spit);CardInHand(spit,foe);
            return PlayId(id) && P().Hand.Count+Q().Hand.Count==0 && P().Board.Single().Id==light && Q().Board.Single().Id==light;});
        W("rain4_monsoon_rain2",id=>{Unit(guard);Unit(guard,foe,true);return PlayId(id) && g.S.AllOnBoard().All(c=>c.TotalDefense==2 && c.TotalAttack==2 && c.TotalOperationCost==2);});
        W("rain4_monsoon_rain3",id=>{var x=Unit(guard);x.AttackedThisTurn=x.MovedThisTurn=true;x.AttackCount=1;
            return PlayId(id) && x.TotalDefense==6 && x.TotalAttack==5 && x.AttacksLeft==1 && !x.MovedThisTurn;});
        W("storm2_thunderstorm",id=>PlayId(id) && Q().Hq==17);
        W("storm2_thunderstorm2",id=>{var x=CardInHand(guard);var y=CardInHand(guard,foe);Unit();Unit(guard,foe,true);
            return PlayId(id) && x.KreditCost==2 && y.KreditCost==4 && P().Board.Count==1 && g.S.Frontline.Count==1;});
        W("storm2_thunderstorm3",id=>{var x=Unit(guard,foe);return PlayId(id) && x.Destroyed && Q().Hq==20;});
        W("storm3_tropical_storm",id=>{CardInHand(light);CardInHand(light,foe);CardInHand(spit,foe);
            return PlayId(id) && P().Hand.Count==2 && Q().Hand.Count==2;});
        W("storm3_tropical_storm2",id=>{var x=Unit(guard,foe,true);return PlayId(id) && x.Destroyed && g.S.FrontlineOwner==Side.None;});
        W("storm3_tropical_storm3",id=>{var x=Unit(guard,foe);return PlayId(id,hq:true) && Q().Hq==17 && x.TotalDefense==1;});
        W("storm4_cyclone",id=>{var x=Unit(guard,foe);CardInHand(light);
            return PlayId(id) && P().Hq==16 && P().Hand.Count==4 && Q().Hq==20 && x.TotalDefense==4;});
        W("storm4_cyclone2",id=>{var a=Unit(guard,foe);var b=Unit(guard,foe);var c=Unit(guard,foe);
            return PlayId(id,b) && a.TotalDefense==2 && b.Destroyed && c.TotalDefense==2;});
        W("storm4_cyclone3",id=>{Unit(guard);Unit(guard,foe,true);return PlayId(id) && Q().Board.Count==1 &&
            P().Hand.Count==1 && g.S.Frontline.Count==0;});
        W("sunny2_heatwave",id=>{var x=Unit(spit);var y=Unit(guard,foe);return PlayId(id) && x.TotalAttack==8 && y.TotalAttack==5 &&
            End() && x.TotalAttack==5 && y.TotalAttack==3;});
        W("sunny2_heatwave2",id=>{var x=Unit(guard);return PlayId(id) && x.TotalAttack==4 && x.TotalOperationCost==0 &&
            End() && x.TotalAttack==3 && x.TotalOperationCost==1;});
        W("sunny2_heatwave3",id=>{P().KreditSlots=4;return PlayId(id) && PlayId(guard) && Q().Hq==17 &&
            g.Muster(self,guard)!=null && Q().Hq==17 && End() && End() && PlayId(guard) && Q().Hq==17;});
        W("sunny3_jungle_fever",id=>{var x=Unit(guard);var y=Unit(U+"welsh_regiment",foe);var z=Unit(spit);
            return PlayId(id) && !x.Pinned && !z.Pinned && z.TotalAttack==8 && !y.Pinned && y.TotalAttack==6 &&
                g.Apply(g.LegalActions().FirstOrDefault(a=>a.Type==ActionType.Attack && a.SourceId==z.InstanceId && a.TargetId==0)) &&
                End() && x.Pinned && x.PinnedTurns==2 && !z.Pinned && !y.Pinned && z.TotalAttack==5 && y.TotalAttack==3 &&
                End() && x.PinnedTurns==1 && End() && !x.Pinned && x.TotalAttack==3;});
        W("sunny3_jungle_fever2",id=>{var x=Unit(guard);return PlayId(id,x) && P().Board.Count==2 && P().Board[1].Id==guard &&
            P().Board[1].Pinned && !x.Pinned && End() && !P().Board[1].Pinned;});
        W("sunny3_jungle_fever3",id=>{P().KreditSlots=4;return PlayId(id) && PlayId(guard) && P().Board[0].TotalAttack==5 &&
            P().Board[0].Has(Kw.Blitz) && g.Muster(self,guard) is { TotalAttack: 5 } copy && copy.Has(Kw.Blitz) &&
            End() && End() && PlayId(guard) && !P().Board[2].Has(Kw.Blitz);});
        W("sunny4_scorching_sun",id=>{CardInHand(guard);CardInHand(light);CardInHand(blast);return PlayId(id) && P().Hand.Count==1 &&
            P().Board.Count==2 && P().Board.All(u=>u.Pinned) && End() && P().Board.All(u=>!u.Pinned);});
        W("sunny4_scorching_sun2",id=>{var x=Unit(guard);return PlayId(id) && x.TotalAttack==6 && x.TotalDefense==6;});
        W("sunny4_scorching_sun3",id=>{
            var x=Unit(spit);var y=Unit(guard);var z=Unit(guard,foe);
            return PlayId(id) && x.TotalAttack==5 && y.TotalOperationCost==1 && x.TotalOperationCost==0 &&
                g.Apply(g.LegalActions().FirstOrDefault(a=>a.SourceId==x.InstanceId && a.TargetId==z.InstanceId &&
                    a.Type==ActionType.Attack)) && Q().Hq==15 && z.Destroyed && End() && x.TotalOperationCost==2;
        });
        Probe("同回合跨类别只可打出一张天气，非法直调无副作用，双方各自刷新",()=>{
            P().KreditSlots=Q().KreditSlots=6;
            var first=CardInHand(E+"rain2_deluge");var second=CardInHand(E+"storm2_thunderstorm");
            var stale=g.LegalActions().First(x=>x.SourceId==second.InstanceId);
            if(!PlayId(first.Id))return false;
            stale.HandIndex=0;
            int k=P().Kredits;
            return !g.LegalActions().Any(x=>x.SourceId==second.InstanceId) && !g.Apply(stale) && P().Kredits==k &&
                P().Hand.Single()==second && End() && PlayId(E+"rain2_deluge") && End() && PlayId(second.Id);
        });
        Probe("季风雨合并选取两张最高费牌，战场移除，手牌强制弃置",()=>{
            var x=Unit(guard,foe,true);var y=CardInHand(kent,foe);var z=Unit(light,foe);
            return PlayId(E+"rain4_monsoon_rain") && Q().Removed.Single()==x && !x.Destroyed && x.Loc==Loc.Removed &&
                y.Loc==Loc.Discard && Q().Discard.Single()==y && !y.Destroyed && Q().Board.Single()==z && g.S.FrontlineOwner==Side.None;
        });
        Probe("随机撤退后从剩余场上单位选取消灭目标",()=>{
            var x=Unit(guard,foe);return PlayId(E+"storm3_tropical_storm2") && Q().Hand.Single()==x && !x.Destroyed;
        });
        Probe("骄阳后入场空军同样免费，直击总部同时触发额外伤害",()=>{
            if (!PlayId(E+"sunny4_scorching_sun3") || !PlayId(spit))return false;
            var x=P().Board.Single();
            return x.TotalOperationCost==0 && g.Apply(g.LegalActions().FirstOrDefault(a=>a.Type==ActionType.Attack &&
                a.TargetId==0 && a.SourceId==x.InstanceId)) && Q().Hq==10;
        });
        Probe("骄阳从手牌加入时不重复部署，支援线满保留多余手牌",()=>{
            for (int i=0;i<Rules.MaxSupportUnits-1;i++)Unit();
            var a=CardInHand(U+"3rd_morskoi_pekhoty");var b=CardInHand(U+"3rd_morskoi_pekhoty");
            return PlayId(E+"sunny4_scorching_sun") && P().Board.Count==Rules.MaxSupportUnits && P().Hand.Count==1 &&
                new[]{a,b}.Count(x=>x.Loc==Loc.Board && x.Pinned)==1 && P().Board[^1].Id==a.Id;
        });
    }
}
