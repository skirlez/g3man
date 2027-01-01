using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using g3man.Core.Git;
using g3man.Core.Models;
using g3man.Core.Util;
using gmlp;
using gmlpv2;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using PatchCommon;
using Underanalyzer;
using Underanalyzer.Decompiler;
using UndertaleModLib;
using UndertaleModLib.Compiler;
using UndertaleModLib.Decompiler;
using UndertaleModLib.Models;
using UndertaleModLib.Util;

namespace g3man.Core.Patching;

public class DatafilePatcher(Action<string> setStatus) {
	public const string CleanDataName = "clean_data.win";
	public const string CleanDataBackupName = "BACKUP_clean_data.win";

	enum OverlapBehavior {
		ImplicitlyFakeExplicitlyOverride,
		ExplicitlyFakeImplicitlyOverride,
		AllExplicit,
	}
	private OverlapBehavior overlapBehavior = OverlapBehavior.ImplicitlyFakeExplicitlyOverride;

	/**
	* Keeps track of overriden assets so we don't override the same asset more than once.
	*/
	private HashSet<UndertaleObject> overridenAssets = new HashSet<UndertaleObject>();
	
	private const string OVERRIDE_PREFIX = "g3man_override_";
	private const string FAKE_PREFIX = "g3man_fake_";
	private const string IGNORE_PREFIX = "g3man_ignore_";
	
	private static readonly ScriptOptions scriptOptions = ScriptingUtil.CreateDefaultScriptOptions();
	
	/**
	 * If the resource should be excluded according to the patcher's settings, return the object it
	 * is supposed to mimic.
	 * Otherwise returns null.
	 */
	private T? GetMimicedResource<T>(Dictionary<string, T> nameMap, T resource) where T : UndertaleNamedResource {
		string name = resource.Name.Content;
		if (overlapBehavior == OverlapBehavior.ImplicitlyFakeExplicitlyOverride) {
			if (!nameMap.ContainsKey(name))
				return default(T);
			return nameMap[name];
		}

		Debug.Assert(overlapBehavior == OverlapBehavior.ExplicitlyFakeImplicitlyOverride 
					|| overlapBehavior == OverlapBehavior.AllExplicit);
		if (!name.StartsWith(FAKE_PREFIX))
			return default(T);

		string substr = name.Substring(FAKE_PREFIX.Length);
		if (!nameMap.ContainsKey(substr))
			return default(T);
		return nameMap[substr];
	}
	
	/**
	 * If the resource should override some other resource according to the patcher's settings, return the object it should replace.
	 * Otherwise returns null.
	 */
	private T? GetResourceToOverride<T>(IList<T?> list, T resource) where T : UndertaleNamedResource {
		string name = resource.Name.Content;
		if (overlapBehavior == OverlapBehavior.ImplicitlyFakeExplicitlyOverride 
				|| overlapBehavior == OverlapBehavior.AllExplicit) {
			if (!name.StartsWith(OVERRIDE_PREFIX))
				return default(T);
			return list.ByName(name.Substring(OVERRIDE_PREFIX.Length));
		}
		Debug.Assert(overlapBehavior == OverlapBehavior.ExplicitlyFakeImplicitlyOverride);
		T? old = list.ByName(name);
		return old;
	}
	
	// every null check here is warranted and added because i found it in the wild at some point
	private void MergeLists<T>(IList<T?>? to, IList<T?>? from, bool canMimic = true, Func<T, Dictionary<string, T>, bool>? process = null) where T : UndertaleNamedResource {
		if (to is null || from is null)
			return;
		Dictionary<string, T>? nameMap = null;
		if (canMimic || process != null)
			nameMap = to.Where(t => t is not null).ToDictionary(t => t!.Name.Content)!;
		foreach (T? resource in from) {
			if (resource is null) 
				continue;
			if (resource.Name.Content.StartsWith(IGNORE_PREFIX))
				continue;
			if (canMimic && GetMimicedResource(nameMap!, resource) is not null)
				continue;
			if (process is not null) {
				if (!process(resource, nameMap!))
					continue;
			}
			to.Add(resource);
		}
		HandleOverrides(to, from);
	}

	
	// TODO:
	// Calls GetResourceToOverride for each overrider (uses ByName, very bad performance with many overriders)
	private void HandleOverrides<T>(IList<T?> to, IList<T?> from) where T : UndertaleNamedResource {
		List<T> overriders = from.Where(resource => resource is not null).Where(resource => resource!.Name.Content.StartsWith(OVERRIDE_PREFIX)).ToList()!;
		foreach (T overrider in overriders) {
			T? old = GetResourceToOverride(to, overrider);
			if (old is null || overridenAssets.Contains(old)) {
				continue;
			}
			
			// This is a bit dumb but it's probably the cleanest way to go about this.
			// UndertaleModTool doesn't keep track of indices to the Data's resource lists, but just keeps references.
			// For example, UndertaleGameObject stores the reference to the UndertaleSprite it uses. If we were to replace the sprite at that index,
			// It would not do anything for the object's sprite. So, we set each field of the instance.
			
			// Specifically we swap their fields because I'm worried about the saving possibly not working because of unwritten pointers,
			// if that turns out to not be an issue the swap can be removed.
			FieldInfo[] fields = old.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
			foreach (FieldInfo field in fields) {
				
				// don't wanna swap the object names
				if (field.Name == "<Name>k__BackingField")
					continue;
				
				object? temp = field.GetValue(overrider);
				field.SetValue(overrider, field.GetValue(old));
				field.SetValue(old, temp);
			}

			overridenAssets.Add(old);
		}
	}

	private record struct MergeProduct(HashSet<string> GroupsToUpdate, HashSet<string> GroupsToCopy);

	public static readonly string SCRIPT_PREFIX = "gml_Script_";
	/**
	 * Namespace the names of functions with "@modId@", in accordance to NamespacingOptions.
	 *
	 * Returns a dictionary mapping function names to their new namespaced names. Even if a function wasn't namespaced,
	 * its name gets added to the dictionary with the same name as the value.
	 */
	private Dictionary<string, string> autoNamespace(UndertaleData data, List<string> functionsAndScripts, string modId, NamespacingOptions namespacingOptions) {
		Dictionary<string, string> mapping = new();
		foreach (string name in functionsAndScripts) {
			if (namespacingOptions.Scheme.IsExcluded(name)) 
				continue;
			UndertaleScript? globalScript = data.Scripts.ByName(name);
			if (globalScript is not null) {
				if (globalScript.Code.Name.Content.StartsWith("gml_GlobalScript_")) {
					UndertaleString newName = data.Strings.MakeString($"@{modId}@{name}");
					globalScript.Name = newName;
					UndertaleFunction? function = data.Functions.ByName(name);
					if (function is not null)
						function.Name = newName;
					mapping[name] = newName.Content;
				}
			}
			UndertaleScript? script = data.Scripts.ByName($"{SCRIPT_PREFIX}{name}");
			if (script is not null) {
				UndertaleString newName = data.Strings.MakeString($"@{modId}@{name}");
				UndertaleFunction? function = data.Functions.ByName(name);
				if (function is not null)
					function.Name = newName;
				
				// Renaming the variable associated with a function is basically done for correctness.
				// It's probably possible to make everything behave as it does without doing this step,
				// but it would be Jank.
				UndertaleVariable? variable = data.Variables.ByName(name);
				if (variable is not null)
					CodeFixer.RenameVariableOrCreateNew(data, script, variable, newName);

				// should be fine to rename directly
				script.Name.Content = $"{SCRIPT_PREFIX}@{modId}@{name}";
				mapping[name] = newName.Content;
			}
		}

		return mapping;
	}

	/**
	* Namespace the names of uncallable functions with "modId@". (the initial @ is dropped as these should remain uncallable)
	*
	* This is just done to make sure some uncallable functions in the datafile don't share names (as there can be issues from these conflicts)
	* 
	* A determined user could probably create a normal function that fools this function. They deserve whatever will happen to their function.
	*/
	private static void namespaceUncallable(UndertaleData data, string modId) {
		foreach (UndertaleFunction function in data.Functions) {
			string name = function.Name.Content;
			/*
			anonymous scripts:
			these look like "gml_Script_anon@X(location string)"
			they're generated whenever you have an anonymous function in a code file.
			I don't know how X is obtained (seems to be just the text position of the function at compile time),
			but if there is a name collision, the runner can run the wrong one!
			*/
			if (name.StartsWith($"{SCRIPT_PREFIX}anon@")) {
				function.Name.Content = $"{SCRIPT_PREFIX}{modId}@{name.Substring(SCRIPT_PREFIX.Length)}";
				continue;
			}
			/*
			 struct initializers:
			 these look like "gml_Script____struct___X(location string)"
			 and appear to be generated when you create a struct inline.
			 X seems to just increment per usage in the datafile. If a name collision occurs here it can also make
			 the runner run the wrong one.
			*/
			if (name.StartsWith($"{SCRIPT_PREFIX}___struct___"))
				function.Name.Content = $"{SCRIPT_PREFIX}{modId}@{name.Substring(SCRIPT_PREFIX.Length)}";
		}
	}

	/**
	* Merges (as in, copies all data) from `modData` into `data`.
	*
	* This is pretty old code. I don't remember how much of it is necessary or could be improved.
	*/
	private MergeProduct merge(UndertaleData data, UndertaleData modData, string modFolderPath) {
		
		int stringListLength = data.Strings.Count;
		uint addInstanceId = data.GeneralInfo.LastObj - 100000;
		data.GeneralInfo.LastObj += modData.GeneralInfo.LastObj - 100000;
		int lastTexturePage = data.EmbeddedTextures.Count - 1;
		int lastTexturePageItem = data.TexturePageItems.Count - 1;
		Dictionary<UndertaleEmbeddedTexture, int> dict = new();
		foreach (UndertaleEmbeddedTexture embeddedTexture in modData.EmbeddedTextures) {
			if (embeddedTexture.TextureInfo.Name.Content == "__YY__0fallbacktexture.png_YYG_AUTO_GEN_TEX_GROUP_NAME_")
				continue;
			UndertaleEmbeddedTexture newTexture = new();
			lastTexturePage++;
			newTexture.Name = new UndertaleString("Texture " + lastTexturePage);
			newTexture.TextureData.Image = embeddedTexture.TextureData.Image;
			data.EmbeddedTextures.Add(newTexture);
			dict.Add(embeddedTexture, lastTexturePage);
		}
		
		// TODO: I think instead of adding texture entries per sprite, bg, and font,
		// all texture entries could maybe just be added together
		
		MergeLists(data.Sprites, modData.Sprites, canMimic: true, (sprite, _) => {
			foreach (UndertaleSprite.TextureEntry textureEntry in sprite.Textures) {
				int newIndex = dict[textureEntry.Texture.TexturePage];
				textureEntry.Texture.TexturePage = data.EmbeddedTextures[newIndex];
				lastTexturePageItem++;
				textureEntry.Texture.Name = new UndertaleString("PageItem " + lastTexturePageItem);
				data.TexturePageItems.Add(textureEntry.Texture);
			}
			return true;
		});
		Dictionary<string, UndertaleBackground> backgroundsNameMap = new();
		foreach (UndertaleBackground bg in data.Backgrounds) {
			if (bg is null)
				continue;
			backgroundsNameMap[bg.Name.Content] = bg;
		}


		MergeLists(data.Backgrounds, modData.Backgrounds, canMimic: true, (bg, _) => {
			if (bg.Texture is not null) {
				int newIndex = dict[bg.Texture.TexturePage];
				bg.Texture.TexturePage = data.EmbeddedTextures[newIndex];
				lastTexturePageItem++;
				bg.Texture.Name = new UndertaleString("PageItem " + lastTexturePageItem);
				data.TexturePageItems.Add(bg.Texture);
			}
			return true;
		});

		// TODO: this is the same as the above
		MergeLists(data.Fonts, modData.Fonts, canMimic: true, (font, _) => {
			if (font.Texture is not null) {
				int newIndex = dict[font.Texture.TexturePage];
				font.Texture.TexturePage = data.EmbeddedTextures[newIndex];
				lastTexturePageItem++;
				font.Texture.Name = new UndertaleString("PageItem " + lastTexturePageItem);
				data.TexturePageItems.Add(font.Texture);
			}
			return true;
		});
		
		Dictionary<UndertaleAudioGroup, int> audioGroupLengths = data.Sounds.GroupBy(x => x.AudioGroup)
			.ToDictionary(group => group.Key, group => group.Count());

		Dictionary<string, UndertaleAudioGroup> audioGroupNameMap = data.AudioGroups.Where(t => t is not null).ToDictionary(t => t!.Name.Content)!;

		MergeLists(data.AudioGroups, modData.AudioGroups, canMimic: true);
		MergeLists(data.EmbeddedAudio, modData.EmbeddedAudio, canMimic: false);
		

		// audiogroups to copy from the mod folder to the game folder
		HashSet<string> groupsToCopy = new();
		// audiogroups that must be updated to add modded audio over
		HashSet<string> groupsToUpdate = new();
		
		MergeLists(data.Sounds, modData.Sounds, canMimic: true, (sound, _) => {
			if (sound.AudioGroup == modData.AudioGroups[0]) {
				// streamed or embedded audio has go in the default audiogroup
				sound.AudioGroup = data.AudioGroups[0];
				if (sound.Flags.HasFlag(UndertaleSound.AudioEntryFlags.IsEmbedded)) {
					// we don't need to do anything, embedded sound was already added
				}
				else
					sound.File.Content = $"{modFolderPath}/{sound.File.Content}";
			}
			else {
				UndertaleAudioGroup? groupFromGame = GetMimicedResource(audioGroupNameMap, sound.AudioGroup);
				if (groupFromGame is not null) {
					// this sound is supposed to belong to some base game group
					sound.AudioGroup = groupFromGame;
					// we will need to update the appropriate audiogroup file after this
					sound.AudioID += audioGroupLengths[groupFromGame];
					
					groupsToUpdate.Add(sound.AudioGroup.Name.Content);
				}
				else {
					// this sound belongs to an audiogroup of this mod
					// we will need to copy this audiogroup to the game folder
					groupsToCopy.Add(sound.AudioGroup.Name.Content);
				}
			}
			return true;
		});
		
		MergeLists(data.Code, modData.Code, canMimic: false);
		
		foreach (UndertaleFunction function in modData.Functions) {
			if (isBuiltinFunction(modData, function))
				continue;
			data.Functions.Add(function);
			function.NameStringID += stringListLength;
		}

		foreach (UndertaleVariable variable in modData.Variables) {
			data.Variables.Add(variable);

			if (variable.VarID == variable.NameStringID && variable.VarID != 0)
				variable.VarID += stringListLength;
			
			variable.NameStringID += stringListLength;
			
		}
		
		data.MaxLocalVarCount = Math.Max(data.MaxLocalVarCount, modData.MaxLocalVarCount);

		if (modData.CodeLocals is not null) {
			foreach (UndertaleCodeLocals locals in modData.CodeLocals)
				data.CodeLocals.Add(locals);
		}

		MergeLists(data.Scripts, modData.Scripts, canMimic: false);
		
		Dictionary<string, UndertaleGameObject> gameObjectNameMap = data.GameObjects.Where(t => t is not null).ToDictionary(t => t!.Name.Content)!;
		
		MergeLists(data.GameObjects,  modData.GameObjects, canMimic: true, (gameObject, nameMap) => {
			UndertaleGameObject parent = gameObject.ParentId;
			if (parent is not null) {
				UndertaleGameObject? parentFromGame = GetMimicedResource(nameMap, parent);
				if (parentFromGame is not null)
					gameObject.ParentId = parentFromGame;
			}
			return true;
		});
		
		foreach (UndertaleGameObject obj in modData.GameObjects) {
			UndertaleGameObject? overriden = GetResourceToOverride(data.GameObjects, obj);
			UndertaleGameObject gameObject = overriden ?? obj;

			// This is probably always true.
			if (gameObject.Events.Count >= 5) {
				// If there are any collision events, we have to either correct the index used
				// or if it's a fake object switch to that one
				UndertalePointerList<UndertaleGameObject.Event>? collisionEvents = gameObject.Events[4];
				foreach (UndertaleGameObject.Event? collisionEvent in collisionEvents) {
					int objectIndex = (int)collisionEvent.EventSubtype;
					UndertaleGameObject collisionObject = modData.GameObjects[objectIndex];

					UndertaleGameObject? collisionObjectFromGame = GetMimicedResource(gameObjectNameMap, collisionObject);
					objectIndex = data.GameObjects.IndexOf(collisionObjectFromGame ?? collisionObject);

					collisionEvent.EventSubtype = (uint)objectIndex;
				}
			}
		}


		if (!(modData.Rooms.Count == 1 && modData.Rooms[0].Name.Content == "g3man_must_exist")) {
			{
				Dictionary<string, UndertaleRoom> nameMap = data.Rooms.ToDictionary(t => t.Name.Content);
				foreach (UndertaleResourceById<UndertaleRoom, UndertaleChunkROOM> room in
						modData.GeneralInfo.RoomOrder) {
					if (GetMimicedResource(nameMap, room.Resource) is not null)
						continue;
					data.GeneralInfo.RoomOrder.Add(room);
				}
			}
			MergeLists(data.Rooms, modData.Rooms, canMimic: true, (room, _) => {
				foreach (UndertaleRoom.Layer layer in room.Layers) {
					if (layer.LayerType == UndertaleRoom.LayerType.Instances) {
						foreach (UndertaleRoom.GameObject gameObject in layer.InstancesData.Instances) {
							gameObject.InstanceID += addInstanceId;
							UndertaleGameObject? mimic = GetMimicedResource(gameObjectNameMap, gameObject.ObjectDefinition);
							if (mimic is not null)
								gameObject.ObjectDefinition = mimic;
						}
					}

					if (layer.LayerType == UndertaleRoom.LayerType.Tiles) {
						if (layer.TilesData.Background == null)
							continue;
						UndertaleBackground? mimic = GetMimicedResource(backgroundsNameMap, layer.TilesData.Background);
						if (mimic is not null)
							layer.TilesData.Background = mimic;
					}
				}

				return true;
			});
		}

		MergeLists(data.AnimationCurves, modData.AnimationCurves);
		
		// TODO: test these
		MergeLists(data.ParticleSystems, modData.ParticleSystems);
		MergeLists(data.ParticleSystemEmitters, modData.ParticleSystemEmitters, canMimic: false);
		MergeLists(data.Sequences, modData.Sequences);
		MergeLists(data.Timelines, modData.Timelines);
		MergeLists(data.Paths, modData.Paths);
		MergeLists(data.Shaders, modData.Shaders);
		
		foreach (UndertaleGlobalInit script in modData.GlobalInitScripts)
			data.GlobalInitScripts.Add(script);

		foreach (UndertaleString str in modData.Strings)
			data.Strings.Add(str);
		
		data.GeneralInfo.FunctionClassifications |= modData.GeneralInfo.FunctionClassifications;
		
		MergeTags(data, modData);
		
		return new MergeProduct(groupsToUpdate, groupsToCopy);
	}

	private void MergeTags(UndertaleData data, UndertaleData modData) {
		if (modData.Tags is not null) {
			// todo i don't know if this is the best way to initialize
			if (data.Tags is null) {
				UndertaleChunkTAGS chunk = new();
				chunk.Object = new UndertaleTags();
				chunk.Object.Tags = new UndertaleSimpleListString();
				chunk.Object.AssetTags = new();
				data.FORM.Chunks["TAGS"] = chunk;
			}

			foreach (UndertaleString tag in modData.Tags.Tags) {
				data.Tags!.Tags.Add(tag);
			}
			foreach (KeyValuePair<int, UndertaleSimpleListString> kvp in modData.Tags.AssetTags) {
				int code = kvp.Key;
				int modIndex = code & 0xFFFFFF;
				int type = code >> 24;
				IList modList;
				IList list;
				if (type == 0) {
					modList = (IList)modData.GameObjects;
					list = (IList)data.GameObjects;
				}
				else if (type == 1) {
					modList = (IList)modData.Sprites;
					list = (IList)data.Sprites;
				}
				else if (type == 5) {
					modList = (IList)modData.Scripts;
					list = (IList)data.Scripts;
					modIndex -= 100000;
				}
				else {
					throw new Exception($"TODO: other types for tags. need to Research this. sorry");
				}
				
				UndertaleNamedResource res = (UndertaleNamedResource)modList[modIndex]!;
				// TODO: support mimiced assets
				
				int newIndex = list.IndexOf(res);
				if (newIndex == -1)
					continue;
				int tagIndex = UndertaleTags.GetAssetTagID(data, res);

				if (data.Tags!.AssetTags.ContainsKey(tagIndex)) {
					UndertaleSimpleListString tagsList = data.Tags!.AssetTags[tagIndex];
					foreach (UndertaleString tag in kvp.Value)
						tagsList.Add(tag);
				}
				else
					data.Tags!.AssetTags.Add(tagIndex, kvp.Value);
			}
		}
	}


	public class PatcherException : Exception {
		private string otherMessage;
		public PatcherException(string message) : base(message) {
			this.otherMessage = "";
		}
		public PatcherException(string message, Exception inner) : base(message) {
			otherMessage = inner.ToString();
		}
		public PatcherException(string message, string otherMessage) : base(message) {
			this.otherMessage = otherMessage;
		}
		public override string ToString() {
			if (!hasOtherMessage())
				return ToStringWithoutOther();
			return $"{Message}:\n{otherMessage}";
		}
		private bool hasOtherMessage() {
			return otherMessage != "";
		}
		public string ToStringReplacingOther(string replaceOther) {
			if (hasOtherMessage())
				return $"{Message}! {replaceOther}";
			return ToStringWithoutOther();
		}
		public string ToStringWithoutOther() {
			return Message;
		}


	}
	
	public struct PatchProduct(UndertaleData data, List<AudioGroupTransfer> transfers) {
		public UndertaleData Data = data;
		public List<AudioGroupTransfer> AudioGroupTransfers = transfers;
	}
	
	void runModScriptIfExists(Mod mod, string path, string modsFolder, ScriptGlobals globals) {
		if (path == "")
			return;
		string relativePath = Path.Combine(mod.ModId, path);
		setStatus($"Running script: {relativePath}");
			
		string fullStringPath = Path.Combine(modsFolder, relativePath);
		string code;
				
		try {
			code = File.ReadAllText(fullStringPath);
		}
		catch (Exception e) {
			throw new PatcherException($"Failed to read script belonging to {mod.Identify()}", e);
		}
		
		// makes errors point to the path of the script
		code = $"#line 1 \"{relativePath}\"\n" + code;
		try {
			CSharpScript.EvaluateAsync(code, scriptOptions, globals);
		}
		catch (CompilationErrorException e) {
			throw new PatcherException($"Script belonging to {mod.Identify()} threw an exception", e.GetBaseException().Message);
		}
	}
	
	
	public PatchProduct Patch(List<Mod> mods, Profile profile, 
			string modsFolder, string relativeProfilePath, string relativeProfileLivePath, UndertaleData data, bool allowModScripting) 
	{
		List<string> issues = CheckModApplicationIssues(mods, allowModScripting);
		if (issues.Count > 0) {
			StringBuilder sb = new();
			for (int i = 0; i < issues.Count; i++) {
				var issue = issues[i];
				sb.Append($"\n{i + 1}. {issue}");
			}
			throw new PatcherException($"Encountered issues that are preventing mod application!{sb}");
		}
		
		// keep track of which audiogroups from mods need to be copied into the game folder
		// when files actually need to be written
		// TODO: For GameMaker 2024.14 we don't actually need to do this apparently, since audiogroups have a path variable
		List<AudioGroupTransfer> audioGroupTransfers = new();
		
		Assets vanillaAssets = getAllIndices(data, functions: getAllCallableFunctionAndScriptNames(data).ToDictionary(x => x));

		Assets prevAssets = vanillaAssets;
		Dictionary<string, Assets> modIndices = new();
		
		foreach (Mod mod in mods) {
			if (mod.DatafilePath == "") {
				Assets emptyAssets = EmptyIndices(prevAssets);
				modIndices[mod.ModId] = emptyAssets;
				prevAssets = emptyAssets;
				continue;
			}
			setStatus($"Merging: {mod.DisplayName}");
			string fullDatafilePath = Path.Combine(modsFolder, mod.ModId, mod.DatafilePath);
			UndertaleData modData;
			try {
				using FileStream stream = new(fullDatafilePath, FileMode.Open, FileAccess.Read);
				modData = UndertaleIO.Read(stream);
			}
			catch (Exception e) {
				throw new PatcherException($"Failed to load the datafile of {mod.Identify()}", e);
			}


			runModScriptIfExists(mod, mod.PreMergeScriptPath, modsFolder, new ScriptGlobals(data, modData));
			
			List<string> functionsAndScriptNames = getAllCallableFunctionAndScriptNames(modData);
			Dictionary<string, string> modFunctions = autoNamespace(modData, functionsAndScriptNames, mod.ModId, mod.NamespacingOptions);
			namespaceUncallable(modData, mod.ModId);
			
			//ReferenceFixer.FixReferences(modData);
			
			MergeProduct product;
			try {
				product = merge(data, modData, Path.Combine(relativeProfilePath, mod.ModId));
			}
			catch (Exception e) {
				throw new PatcherException($"Merging {mod.Identify()} failed", e);
			}
			
			// TODO: don't get audio group indices like this please
			// and make this one loop somehow
			foreach (string audioGroup in product.GroupsToCopy) {
				int originalIndex = modData.AudioGroups.IndexOf(modData.AudioGroups.ByName(audioGroup));
				int newIndex = data.AudioGroups.IndexOf(data.AudioGroups.ByName(audioGroup));
				audioGroupTransfers.Add(new AudioGroupTransfer(mod, originalIndex, newIndex, false));
			}
			foreach (string audioGroup in product.GroupsToUpdate) {
				int originalIndex = modData.AudioGroups.IndexOf(modData.AudioGroups.ByName(audioGroup));
				int newIndex = data.AudioGroups.IndexOf(data.AudioGroups.ByName(audioGroup));
				audioGroupTransfers.Add(new AudioGroupTransfer(mod, originalIndex, newIndex, true));
			}

			runModScriptIfExists(mod, mod.PostMergeScriptPath, modsFolder, new ScriptGlobals(data, modData));
			
			Assets assets = getAllIndices(data, modFunctions, prevAssets);
			modIndices[mod.ModId] = assets;
			prevAssets = assets;
		}


		foreach (Mod mod in mods) {
			runModScriptIfExists(mod, mod.PrePatchScriptPath, modsFolder, new ScriptGlobals(data));
		}
		

		GlobalDecompileContext mainContext = new(data);
		CompileGroup mainGroup = new(data, mainContext);
		GameMakerCodeSource source = new(mainGroup);

		string[] requestedAPIs = BuiltinAPIs.GetRequestedAPIs(mods.SelectMany(mod => mod.Imports));
		if (requestedAPIs.Length > 0) {
			BuiltinAPIs.Inject(data, requestedAPIs,
				profile,
				relativeProfilePath,
				relativeProfileLivePath,
				vanillaAssets,
				modIndices,
				mainGroup);
			CompileResult gameAPIResult = mainGroup.Compile();
			if (!gameAPIResult.Successful)
				throw new PatcherException("Failed to insert g3man Builtin API(s)", gameAPIResult.PrintAllErrors(false));
		}
		
		
		List<PatchStep<Mod>> firstPatchSteps = [];
		List<PatchStep<Mod>> lastPatchSteps = [];
		
		foreach (Mod mod in mods) {
			if (mod.Patches.Length != 0)
				setStatus($"Reading patches from: {mod.DisplayName}");
			
			PatchIntentionAggregate<UnitOperations> gmlpIntentionAggregate = new();
			PatchIntentionAggregate<FileRecord> gmlpv2IntentionAggregate = new();
			PatchIntentionAggregate<GitRecord> gitIntentionAggregate = new();
			
			foreach (PatchLocation patchLocation in mod.Patches) {
				string modFolder = Path.Combine(modsFolder, mod.ModId);
				string fullPath = Path.Combine(modFolder, patchLocation.Path);
				
				if (Directory.Exists(fullPath)) {
					foreach (string file in Directory.GetFiles(fullPath, $"*.{patchLocation.Extension}", SearchOption.AllDirectories)) {
						processPatch(file, Path.GetRelativePath(modFolder, file));
					}
				}
				else if (File.Exists(fullPath))
					processPatch(fullPath, patchLocation.Path);
				else
					throw new PatcherException($"Mod {mod.Identify()} specified an invalid patch or patch directory: \"{patchLocation.Path}\"");
				
				
				void processPatch(string patchPath, string relativePath) {
					string patchText;
					try {
						patchText = File.ReadAllText(patchPath).ReplaceLineEndings("\n");
						if (patchLocation.Type == PatchFormatType.GMLP) {
							gmlp.Language.FindIntentions(patchText, relativePath, gmlpIntentionAggregate);
							return;
						}
						if (patchLocation.Type == PatchFormatType.GMLPv2) {
							gmlpv2.Language.FindIntentions(patchText, Path.GetDirectoryName(patchPath), relativePath, gmlpv2IntentionAggregate);
							return;
						}
						if (patchLocation.Type == PatchFormatType.Git) {
							GitPatch.FindIntentions(patchText, Path.GetFileNameWithoutExtension(relativePath), gitIntentionAggregate);
							return;
						}
					}
					catch (Exception e) {
						// TODO: aggregate this error
						throw new PatcherException(
							$"An error occurred while trying to read a patch file at \"{relativePath}\" from {mod.Identify()}", e);
					}
					throw new UnreachableException();
				}
				
			}

			List<string> intentionErrors = gmlpv2IntentionAggregate.GetAllErrors().Concat(gmlpIntentionAggregate.GetAllErrors()).ToList();
			if (intentionErrors.Count != 0) {
				string total = "";
				foreach (string error in intentionErrors) {
					total += error + "\n";
				}
				throw new PatcherException($"Patch intention errors occurred:\n{total}");
			}

			
			gmlpv2IntentionAggregate.AddStepsIfNecessary(firstPatchSteps, lastPatchSteps, source, mod, gmlpv2.Language.Apply);
			gmlpIntentionAggregate.AddStepsIfNecessary(firstPatchSteps, lastPatchSteps, source, mod, gmlp.Language.Apply);
			gitIntentionAggregate.AddStepsIfNecessary(firstPatchSteps, lastPatchSteps, source, mod, GitPatch.Apply);
		}


		lastPatchSteps.Reverse();
		List<PatchStep<Mod>> patchSteps = firstPatchSteps.Concat(lastPatchSteps).ToList();
		int steps = patchSteps.Count;

		int currentStep = 1;
		
		foreach (PatchStep<Mod> step in patchSteps) {
			NamespacedGlobalFunctions namespacedGlobalFunctions = new(data.GlobalFunctions, getModIdsRelevantToMod(step.Owner));
			GlobalDecompileContext context = new(data, namespacedGlobalFunctions);
			CompileGroup group = new(data, context);
			
			setStatus($"Applying patches... (step {currentStep}/{steps})");
			PatchResults patchResults = step.Apply();
		
			if (patchResults.HasErrors()) {
				throw new PatcherException(
					$"Some patches failed to execute:\n{string.Join('\n', patchResults.GetAllErrors())}");
			}
			foreach (KeyValuePair<string, string> pair in patchResults.GetAllResults()) {
				group.QueueCodeReplace(data.Code.ByName(pair.Key), pair.Value);
				source.RemoveFromCache(pair.Key);
			}

			CompileResult compileResult = group.Compile();
			if (!compileResult.Successful) {
				List<PatchInfo> allResponsible = compileResult.Errors.Select(e => e.Code.Name.Content).SelectMany(step.WhoTouches).ToList();
				if (allResponsible.All(info => !info.Critical)) {
					continue;
				}
				
				string detailedError = generateCompileError(compileResult, step, patchResults);
				throw new PatcherException(
					$"Compilation error while applying patches from {step.Owner.Identify()}!" +
					$"\nBelow will be a file-by-file analysis of every compilation error." +
					$"\n\n{detailedError}");
			}
			currentStep++;
		}
	
	
		
		if (profile.SeparateModdedSave)
			data.GeneralInfo.Name.Content = profile.ModdedSaveName;
		
		foreach (Mod mod in mods) {
			runModScriptIfExists(mod, mod.PostPatchScriptPath,  modsFolder, new ScriptGlobals(data));
		}
		
		return new PatchProduct(data, audioGroupTransfers);
	}
	
	public static bool IsDataPatched(UndertaleData data) {
		return data.Scripts.ByName(BuiltinAPIs.ScriptName) is not null;
	}
	
	private List<string> CheckModApplicationIssues(List<Mod> mods, bool allowModScripting) {
		List<string> issues = new();
		List<IGrouping<string, Mod>> idGroups = mods.GroupBy(mod => mod.ModId).ToList();

		if (idGroups.Any(idGroup => idGroup.Count() > 1)) {
			string baseIssue = "You have several mods with the same ID, which is not allowed:";
			foreach (IGrouping<string, Mod> idGroup in idGroups) {
				if (idGroup.Count() > 1)
					baseIssue += $"\n\"{idGroup.Key}\", found {idGroup.Count()} times";
			}
			issues.Add(baseIssue);
			return issues;
		}
		
		
		
		Dictionary<string, Mod> idMap = mods.ToDictionary(mod => mod.ModId);
		foreach (Mod mod in mods) {
			if (mod.TargetPatcherVersion > ProgramConstants.VERSION.Major) {
				issues.Add($"Mod {mod.Identify()} is made for a version of g3man that is too high: {mod.TargetPatcherVersion} (you are on {ProgramConstants.VERSION})");
			}
			
			CheckDepends(mods, mod, idMap, issues);
			CheckBreaks(mods, mod, idMap, issues);
			CheckImports(mods, mod, idMap, issues);
		}

		if (!allowModScripting) {
			foreach (Mod mod in mods) {
				CheckModScripts(issues, mod);
			}
		}
		return issues;
	}

	private void CheckModScripts(List<string> issues, Mod mod) {
		if (mod.HasAnyScripts()) {
			lock (issues) {
				issues.Add($"Mod {mod.Identify()} wants to run scripts, but mod scripting is disabled! Go to settings to enable it.");
			}
		}
	}

	private void CheckDepends(List<Mod> mods, Mod mod, Dictionary<string, Mod> idMap, List<string> issues) {
		foreach (RelatedMod related in mod.Depends) {
			Mod? dependency = idMap!.GetValueOrDefault(related.ModId, null);
			if (dependency is null) {
				lock (issues) {
					issues.Add($"Mod {mod.DisplayName} depends on mod with ID {related.ModId} (version {related.VersionRequirements}), but it is not present");
				}
				return;
			}
			if (!related.VersionRequirements.IsCompatibleWith(dependency.Version)) {
				lock (issues) {
					issues.Add(
						$"Mod \"{mod.DisplayName}\" depends on the mod \"{dependency.DisplayName}\", but the version present isn't compatible "
						+ $"(required: {related.VersionRequirements}, present: {dependency.Version})");
				}
			}

			int index = mods.IndexOf(mod);
			int dependencyIndex = mods.IndexOf(dependency);
			switch (related.OrderRequirement) {
				case OrderRequirement.AfterUs:
					if (dependencyIndex > index) {
						lock (issues) {
							issues.Add(
								$"Mod \"{mod.DisplayName}\" depends on the mod \"{dependency.DisplayName}\", but the dependency must be loaded AFTER it in the order");
						}
					}

					break;
				case OrderRequirement.BeforeUs:
					if (dependencyIndex < index)
						break;
					lock (issues) {
						issues.Add(
							$"Mod \"{mod.DisplayName}\" depends on the mod \"{dependency.DisplayName}\", but the dependency must be loaded BEFORE it in the order");
					}

					break;
			}
		}
	}
	private void CheckBreaks(List<Mod> mods, Mod mod, Dictionary<string, Mod> idMap, List<string> issues) {
		foreach (RelatedMod related in mod.Breaks) {
			Mod? dependency = idMap!.GetValueOrDefault(related.ModId, null);
			if (dependency is null)
				return;
			if (!related.VersionRequirements.IsCompatibleWith(dependency.Version)) {
				return;
			}
			
			string versionHelp = $"Find a version of \"{dependency.DisplayName}\" that does not meet the version requirement: {related.VersionRequirements}";
			string allHelp = $"Reorder the mods/{versionHelp}";
			
			string? issue = null;
			int index = mods.IndexOf(mod);
			int dependencyIndex = mods.IndexOf(dependency);
			switch (related.OrderRequirement) {
				case OrderRequirement.AfterUs:
					if (dependencyIndex > index) {
						issue = $"Mod \"{mod.DisplayName}\" is marked as broken if the mod \"{dependency.DisplayName}\" is loaded AFTER it in the order";
					}

					break;
				case OrderRequirement.BeforeUs:
					if (dependencyIndex < index)
						break;
					issue =	$"Mod \"{mod.DisplayName}\" is marked as broken if the mod \"{dependency.DisplayName}\" is loaded BEFORE it in the order";
					break;
				case OrderRequirement.Irrelevant:
					issue = $"Mod \"{mod.DisplayName}\" is marked as broken if the mod \"{dependency.DisplayName}\" exists.";
					break;
			}

			if (issue is not null) {
				lock (issues) {
					if (related.OrderRequirement == OrderRequirement.Irrelevant)
						issues.Add($"{issue}\n{versionHelp}");
					else
						issues.Add($"{issue}\n{allHelp}");
				}	
			}
		}
	}
	

	private void CheckImports(List<Mod> mods, Mod mod, Dictionary<string, Mod> idMap, List<string> issues) {
		foreach (Import import in mod.Imports) {
			if (BuiltinAPIs.IsImportAskingForUs(import))
				continue;
			
			List<Mod> WhoExports(string name) {
				List<Mod> exporters = [];
				foreach (Mod mod2 in mods) {
					if (mod2.Exports.Contains(name))
						exporters.Add(mod2);
				}
				return exporters;
			}
			
			List<Mod> exporters = WhoExports(import.Name);
			if (exporters.Count == 0) {
				if (import.Contingency is GiveUpContingency) {
					lock (issues) {
						issues.Add($"Mod {mod.Identify()} depends on the import \"{import.Name}\" but it is not provided by anyone.");
					}

					return;
				}
				RecommendContingency contingency = (RecommendContingency)import.Contingency;
				lock (issues) {
 					issues.Add($"Mod {mod.Identify()} depends on the import \"{import.Name}\" but it is not provided by anyone.\nMod's suggestion: Download {contingency.Name} at <a href=\"{contingency.Link}\">{contingency.Link}</a>");
				}
				return;
			}
			if (exporters.Count > 1) {
				string modsResponsibleString = exporters[0].Identify();
				for (int i = 1; i < exporters.Count; i++) {
					modsResponsibleString += $", {exporters[i].Identify()}";
				}
				lock (issues) {
					issues.Add($"Mod {mod.Identify()} depends on the import \"{import.Name}\" but it is provided more than once,\nby the following mods: {modsResponsibleString}");
				}
				return;
			}


		}
	}
	
	
	private string generateCompileError(CompileResult compileResult, PatchStep<Mod> step, PatchResults result) {
		StringBuilder sb = new();
		int number = 1;
			
		// group errors by file
		IEnumerable<IGrouping<UndertaleCode, CompileError>> errors = compileResult.Errors.GroupBy(error => error.Code);
		foreach (IGrouping<UndertaleCode, CompileError> errorGroup in errors) {
			string fileName = errorGroup.Key.Name.Content;
			sb.AppendLine($"{number}. Code filename: {fileName}");

	
			sb.AppendLine($"The following patches from the mod {step.Owner.Identify()} touch this code file:");
			foreach (PatchInfo info in step.WhoTouches(fileName)) {
				sb.AppendLine($"- {info.Name}");
			}

			if (step.WhoTouches(fileName).All(i => !i.Critical)) {
				sb.AppendLine(
					"None of these patch files are marked as critical, so normally this error wouldn't prevent patching.");
			}
			
			sb.AppendLine("========== ERRORS START ==========");
			string[] lines = result.GetResult(fileName).Split('\n');
			int errorIndex = 1;
			HashSet<int> relevantLines = new HashSet<int>();
			const int RADIUS = 5;
			// compiler weirdly likes to repeat some errors so we just check if we already said something before saying it
			HashSet<string> alreadySaid = new HashSet<string>();
			
			foreach (CompileError error in errorGroup) {
				string detailedMessage = error.GenerateDetailedMessage();
				if (!alreadySaid.Contains(detailedMessage)) {
					sb.AppendLine($"{errorIndex}. {detailedMessage}");
					alreadySaid.Add(detailedMessage);
					

					int tryExtractLineNumber() {
						const string LINE_TEXT = " line ";
						int lineTextLocation = detailedMessage.IndexOf(LINE_TEXT, StringComparison.Ordinal);
						if (lineTextLocation == -1)
							return -1;
						
						int spaceAfter = detailedMessage.IndexOf(' ', lineTextLocation + LINE_TEXT.Length);
						if (spaceAfter == -1)
							return -1;
						string numberText = detailedMessage.Substring(lineTextLocation + LINE_TEXT.Length,
							spaceAfter - (lineTextLocation + LINE_TEXT.Length) - 1);
						bool success = int.TryParse(numberText, out int num);
						if (!success) 
							return -1;
						return num;
					}
					int num = tryExtractLineNumber();
					if (num != -1) {
						for (int i = -RADIUS; i < RADIUS; i++) {
							int l = num + i;
							if (l <= lines.Length && l > 0)
								relevantLines.Add(l);
						}
					}

					errorIndex++;
				}
			}
			
			sb.AppendLine("========== ERRORS END ==========");
			if (relevantLines.Count > 0) {
				sb.AppendLine("========== RELEVANT LINES ==========");
				List<int> relevantLinesList = relevantLines.Order().ToList();
				int lastPrintedLine = relevantLinesList[0];
				
				foreach (int i in relevantLinesList) {
					if (i - lastPrintedLine > 1) {
						sb.AppendLine($"--------------------------------");
					}
					sb.AppendLine($"{i}. {lines[i - 1]}");
					lastPrintedLine = i;
				}
				sb.AppendLine("========== RELEVANT LINES END ==========");
			}
			


			number += 1;
		}

		return sb.ToString();
	}

	private static List<string> getModIdsRelevantToMod(Mod mod) {
		List<string> ids = [mod.ModId];
		foreach (RelatedMod relatedMod in mod.Depends) {
			ids.Add(relatedMod.ModId);
		}
		foreach (RelatedMod relatedMod in mod.Suggests) {
			ids.Add(relatedMod.ModId);
		}

		return ids;
	}

	private static bool isBuiltinFunction(UndertaleData data, UndertaleFunction function) {
		// TODO: this causes issues
		//return data.BuiltinList.LookupBuiltinFunction(function.Name.Content) is not null;
		return false;
	}

	/**
	 * Returns all functions that should be callable by mods 
	 */
	private List<string> getAllCallableFunctionAndScriptNames(UndertaleData data) {
		GlobalFunctions globalFunctions = new(data.GlobalInitScripts.Select(x => x.Code));
		List<string> scriptNames = new();
		foreach (UndertaleGlobalInit entry in data.GlobalInitScripts) {
			const string GLOBAL_SCRIPT_PREFIX = "gml_GlobalScript_";
			if (entry.Code.Name.Content.StartsWith(GLOBAL_SCRIPT_PREFIX)) {
				// should always be true
				scriptNames.Add(entry.Code.Name.Content.Remove(0, GLOBAL_SCRIPT_PREFIX.Length));
			}
		}
		return globalFunctions.GetFunctionNames().Concat(scriptNames).Distinct().ToList();
	}

	private static Assets getAllIndices(UndertaleData data, Dictionary<string, string> functions, Assets? previous = null) {
		Assets assets = new();
		assets.Set = new();
		object?[] lists = [data.Sprites, data.Backgrounds, data.GameObjects, data.Rooms, data.Sounds, data.AudioGroups,
							  data.AnimationCurves, data.Fonts, data.ParticleSystems, data.Paths, data.Paths, data.Shaders, data.Sequences, data.Timelines];

		assets.Offsets = new int[lists.Length];
		for (int i = 0; i < lists.Length; i++) {
			object? uncastedList = lists[i];
			if (uncastedList is null)
				continue;
			IEnumerable<UndertaleNamedResource?> enumerable = (IEnumerable<UndertaleNamedResource?>)uncastedList;
			List<UndertaleNamedResource?> list = new(enumerable);
			int offset = previous?.Offsets[i] ?? 0;
			for (int j = offset; j < list.Count; j++) {
				UndertaleNamedResource? asset = list[j];
				if (asset is null)
					continue;
				assets.Set.Add(asset.Name.Content);
			}
				
			assets.Offsets[i] = list.Count;
		}

		assets.Functions = functions;
		return assets;
	}
	private static Assets EmptyIndices(Assets previous) {
		Assets assets = new();
		assets.Set = new();
		assets.Functions = new();
		assets.Offsets = previous.Offsets;
		return assets;
	}

	public struct Assets {
		public HashSet<string> Set;
		public Dictionary<string, string> Functions;
		public int[] Offsets;
	}
}



public class ScriptGlobals(UndertaleData data, UndertaleData? modData = null) {
	public UndertaleData Data = data;
	public UndertaleData? ModData = modData;
}