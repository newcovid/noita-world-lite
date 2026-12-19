using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using NoitaWorld.Content.Items;
using NoitaWorldLite;
using Terraria;

namespace NoitaWorld.Content.UI;

internal static class LitePinyinNames
{
	internal readonly record struct Alias(string DisplayNameSha256, string Full, string Initials);

	// Key each reading to the spell and exact UTF-8 display text from the player's installation.
	// The digest distinguishes an audited built-in or Better Chinese name without including the name itself.
	internal static readonly IReadOnlyDictionary<string, Alias[]> ByActionId =
		new Dictionary<string, Alias[]>(StringComparer.Ordinal) {
			["ACCELERATING_SHOT"] = [
				new("EE13012FE1B3224283B59602DF61434471E43E99C50DC59C1733B1E504C40549", "jiasumodan", "jsmd"),
			],
			["BOUNCE_EXPLOSION"] = [
				new("14819CE2D97FD7CFC926FEA201DCA4B039B19B5981C24ED268384F7EFF2443B5", "baozhatantiao", "bztt"),
			],
			["BOUNCE_SMALL_EXPLOSION"] = [
				new("6AAE8483B7800C2CA9E39FD0FF8F6636AFD5CFAB4C67F747483293DFDEAD5FEA", "xiaoxingbaozhatantiao", "xxbztt"),
			],
			["BUCKSHOT"] = [
				new("DE8B68869E714A210564E810832E50AA1563169DE812E0D3B2F46DD1091C8130", "sanlianmodan", "slmd"),
			],
			["BURST_8"] = [
				new("F4831E1452411CD5083AFD3311E5E480FEA33290BC027BCCAFE487E2A20A0AD5", "bachongshifa", "bcsf"),
			],
			["CHAIN_BOLT"] = [
				new("97EB395FA112D9CF32BD46E523ACC909475FD99F73C1D6E0B8AC5A8D69445933", "lianhuanmodan", "lhmd"),
				new("C665EE0908FEF23A2744ECECD2E9D9EE91766165A8C73FE4E8ADE0E434535EC8", "liansuomodan", "lsmd"),
			],
			["CLIPPING_SHOT"] = [
				new("0E1F793359482DA31A642EF903072D4A0674D3904AF2B246564BE6EDE71D4D93", "chuanzaomodan", "czmd"),
			],
			["CLUSTERMOD"] = [
				new("3B480D95E05852F44E48146B6E335B00813D59515C00553051A453F7AB55092F", "xianbaodan", "xbd"),
				new("4888E920A4B462D3F54890CEB615CEA82BDCED6CA68E4241E0668278E726A3B0", "jishudan", "jsd"),
			],
			["CRUMBLING_EARTH_PROJECTILE"] = [
				new("35F3E9A96EDCB5A0FC10B6425A5F23FBAFB3753CA1CBF21E32B4FC61C3AFADCB", "dizhenmodan", "dzmd"),
			],
			["DECELERATING_SHOT"] = [
				new("6E9D5DD902BF326280645ABDC62D64F53C611DC4278A57F95974D81E2AA2A1A9", "jiansumodan", "jsmd"),
			],
			["DIGGER"] = [
				new("C4D5CC99CEC906192F6DB36F57853E661C6BFBFF471C2B26FFF623161AA1A364", "wajuemodan", "wjmd"),
			],
			["GRENADE"] = [
				new("113FBB056AFA7D713FC58AE5B8EC3B1F39D4204C048B0274F37D0EE17AB60D25", "huoyandan", "hyd"),
			],
			["GRENADE_ANTI"] = [
				new("E6C00C234A7B0A6ED33C69B9BD8EB69C5192B21622287D30AD90042142683D89", "guaiyihuoyandan", "gyhyd"),
			],
			["GRENADE_LARGE"] = [
				new("912F79EA44928C03AE2B415D45BF090A2A0A3A632C33658A1BEA0011F6A5A6F6", "zhuiluodan", "zld"),
				new("DFE151399D2BCC53224C24CA28E5C67FF31449919CBB2E8AA686938A484326B8", "xiazhuihuoyandan", "xzhyd"),
			],
			["GRENADE_TIER_2"] = [
				new("AC7955A4C96F7E25E0C2A0089D3F1F16EAC1949E18BB8615D129EDC6BEDB416D", "daxinghuoyandan", "dxhyd"),
			],
			["GRENADE_TIER_3"] = [
				new("F9DB00914591F444B2E09C60720553D124E3EDE266471255D39E55C232C9A6CD", "juxinghuoyandan", "jxhyd"),
			],
			["GRENADE_TRIGGER"] = [
				new("B0A8C44C509270B8FA22B2EF4508DCB757192696976C98813519ADC015AB8B65", "daiyouchufadehuoyandan", "dycfdhyd"),
				new("9E0901D6E661675FBE18ADB0295FEC820E590BF602E9E69A2FB498BCC1320974", "chufahuoyandan", "cfhyd"),
			],
			["HEAL_BULLET"] = [
				new("7AECD4C5687B4A5B184B551E553A8C74CA739C944AFDEA9F766018226933FD87", "zhiliaomodan", "zlmd"),
			],
			["HEAVY_BULLET"] = [
				new("E6893D50CB7221BF70C0F5151896F4047A9E4189C01A8C9C4EAD5F6F089384F4", "mofadan", "mfd"),
			],
			["HEAVY_BULLET_TIMER"] = [
				new("E10E280F33C8CBB4C65E8C37FEE3043F8ABC956CC58790BB278D0A31858398E0", "daiyoudingshidemofadan", "dydsdmfd"),
				new("D37BBB2548123053C1494649E728B8A96789147E90040BF4A79242295A84B41C", "dingshimofadan", "dsmfd"),
			],
			["HEAVY_BULLET_TRIGGER"] = [
				new("00458299EC4D5ACE9A33CB39BA5D07204C212D067F2DC483C82978860CAF6D25", "daiyouchufademofadan", "dycfdmfd"),
				new("5164856C73B8F892C4ABF1490FA3982DDE385827C1D2D0F0CC3A874F291FDE80", "chufamofadan", "cfmfd"),
			],
			["HOOK"] = [
				new("C87E05654E257A3616F020EA8AD1037D7572FA3D5FF9CEF5038FB7423289F0D8", "zhuagoumodan", "zgmd"),
			],
			["LIGHTNING"] = [
				new("E2FF1ACA2D00249283029A50AB74C2CE6C9027C03AE12D38A6C6BCDDA733167C", "shandiandan", "sdd"),
			],
			["LIGHT_BULLET"] = [
				new("4B4401BBAD0013D9A26DBE41BF192B80244999CE7331E4B4046B121A9EDD1BF6", "huohuadan", "hhd"),
			],
			["LIGHT_BULLET_TIMER"] = [
				new("4BF5D52ADA446FC94983A49F414849C205D034C17A9BF5932334874586A47FC0", "daiyoudingshidehuohuadan", "dydsdhhd"),
				new("3CB43DF5507C48B637ABCB4E7C5DB837C3730DF269C1356E61ABCE87D10F0C12", "dingshihuohuadan", "dshhd"),
			],
			["LIGHT_BULLET_TRIGGER"] = [
				new("F0CCC012D17929B60F340C38157D6CEC75355D258AF74C8836F2A6E4FBE4621B", "daiyouchufadehuohuadan", "dycfdhhd"),
				new("EE6E674313E07A037953DC18A89DD232CFB8DD6229B794A183E196C791A1196C", "chufahuohuadan", "cfhhd"),
			],
			["LIGHT_BULLET_TRIGGER_2"] = [
				new("058DB010BDD3ED206BE6257660DDF1727B175FD6C484E527211380C59C1C4F46", "daiyoushuangchongchufadehuohuadan", "dysccfdhhd"),
				new("CF2E86019F8A8A9463F143B2AEE96A1B33B58311F25FB65D527CC7CFB0A1EF51", "shuangchongchufahuohuadan", "sccfhhd"),
			],
			["LIGHT_SHOT"] = [
				new("91364A6D8AFD37545AD212F7CB8C28C159A032BFB16A263B19C50F0E0ED4CAA1", "qingqiaomodan", "qqmd"),
			],
			["ORBIT_SHOT"] = [
				new("998C282C42452243733557AE0E5F2C9308C66389323B11396A52BE8A2835CF51", "panxuanmodan", "pxmd"),
			],
			["PIERCING_SHOT"] = [
				new("A41B7D68B8EEED8F9394889DBD54025603E72D30245E5EA2F1841C6A6A7BB5BD", "chuancimodan", "ccmd"),
			],
			["ROCKET_DOWNWARDS"] = [
				new("B3E983CD070FA66DEA91F4BB530AC22F83802234937BF1101BCAF94CF8F4C5FE", "xiafangxiangjishumodan", "xfxjsmd"),
				new("E3845D545156F93065EC42F03DFF6D5A832A39AB47EC8E60197F64275F9566EE", "xiaxingjishudan", "xxjsd"),
			],
			["ROCKET_OCTAGON"] = [
				new("58F749F44611107AB0A3E5B8F7144F087AD2B791F7F78DE5F3E5E29E51C99833", "bajiaoxingjishumodan", "bjxjsmd"),
				new("E41500C5A873C7FF286CFA02E7BFFD30E19561F2DEC2567A5464B09188D772F0", "bajiaojishudan", "bjjsd"),
			],
			["SPIRALING_SHOT"] = [
				new("648D0F919B9A78AFB8A47513AA7D282160B0C1E60C0353B9C3B5AD13B324853A", "luoxuanmodan", "lxmd"),
			],
			["SPIRAL_SHOT"] = [
				new("648D0F919B9A78AFB8A47513AA7D282160B0C1E60C0353B9C3B5AD13B324853A", "luoxuanmodan", "lxmd"),
			],
			["SPITTER"] = [
				new("B65EDF0F3D89749D9741458933B74D35D837C4DE1360040A0919CA2305E53505", "fenliedan", "fld"),
			],
			["SPITTER_TIER_2"] = [
				new("055D1BCEF46A9FED2E4DFF50D5935A956C69957F0DCD914830FC29CC0EC25E62", "daxingfenliedan", "dxfld"),
			],
			["SPITTER_TIER_2_TIMER"] = [
				new("6AEAC62DF6B30168DE6E880E2FB57968C8487B4C562977704BE939B246F11CC3", "daiyoudingshidedaxingfenliedan", "dydsddxfld"),
				new("1D7B9FC6DDC7967E373EE6A6E3C53643C54D6B4C8C559935F22D9D9DECF510F9", "dingshidaxingfenliedan", "dsdxfld"),
			],
			["SPITTER_TIER_3"] = [
				new("51C50AEB3591A7AD3C5E7F0BD8342680C527907B781C14BE7526232B0973CE2C", "juxingfenliedan", "jxfld"),
			],
			["SPITTER_TIER_3_TIMER"] = [
				new("D25EDF8D1574D42A2F5154C117A6245C3409FF3C083B26066A1CDEADB9ED4855", "daiyoudingshidejuxingfenliedan", "dydsdjxfld"),
				new("855B3630029922C60280B4998067329219F7F325DD1E87639C6E11E1601F089C", "dingshijuxingfenliedan", "dsjxfld"),
			],
			["SPITTER_TIMER"] = [
				new("AEC3C278D4C637C1E796EDC6DA4BE3E583465100D9A5EBF0614DA0FAEF5FA10A", "daiyoudingshidefenliedan", "dydsdfld"),
				new("22CD027B2E7F1DD6A326063DCCF114764370BC07C01D680C9CFED1101AF97281", "dingshifenliedan", "dsfld"),
			],
			["TELEPORT_PROJECTILE"] = [
				new("0979E1310E0CEFE80A87CB41D26A3C1A96E0266AF5455562A615A97C83EB6C0B", "chuansongmodan", "csmd"),
			],
			["TELEPORT_PROJECTILE_CLOSER"] = [
				new("C0322819A1A501B43B074B81A25C24D32BB8ACC34A60651F7B89A114B7EA34D4", "guijiachuansongmodan", "gjcsmd"),
				new("C81CFB593F467193995FCFB4A8B2CB2786273C37DDA7C0BA55BB1FE23982E3B4", "zhuaqumodan", "zqmd"),
			],
			["TELEPORT_PROJECTILE_SHORT"] = [
				new("B31348E5ACFED1851721155EEB8BE81E2FEC81C4F16F97518B2758DC7F90599F", "xiaochuansongmodan", "xcsmd"),
				new("81FA0D76D5F25E6A223B2B17AEE9FB6E13DF9AB9567016D20FDD928CC12D37A1", "xiaochuansongdan", "xcsd"),
			],
			["ZERO_DAMAGE"] = [
				new("26840AE70179DAFB06F73B42B4485DC2095C07E8834BD1E68BD452CB2B8F2223", "guilingmodan", "glmd"),
			],
		};

	internal static bool Matches(Item item, string query, bool useItemName = false)
	{
		if (item?.ModItem is not SpellItem { Mod: NoitaWorldMod } spell ||
			!ByActionId.TryGetValue(spell.Action.Id, out var aliases))
			return false;

		query = query.Replace(" ", "");
		string displayNameHash = null;
		foreach (var alias in aliases) {
			if (!alias.Full.Contains(query, StringComparison.OrdinalIgnoreCase) &&
				!alias.Initials.Contains(query, StringComparison.OrdinalIgnoreCase))
				continue;
			displayNameHash ??= Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(useItemName ? item.Name : Lang.GetItemNameValue(item.type))));
			if (displayNameHash == alias.DisplayNameSha256)
				return true;
		}
		return false;
	}
}
