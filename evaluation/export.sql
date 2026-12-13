SELECT coalesce(json_agg(row_to_json(p)), '[]') FROM (
 SELECT p."Id" AS id, p."ProfileId" AS author, p."CreatedAt" AS "createdAt",
 p."Privacy" AS privacy, p."IsArchived" AS archived, p."IsNSFW" AS nsfw,
 p."DeletedDayExpiredAt" AS "deletedAt", a."PrivacyLevel" AS "authorPrivacy",
 a."IsBanned" AS banned, a."BannedUntil" AS "bannedUntil",
 ARRAY(SELECT m."Url" FROM "PostMedias" m WHERE m."PostId"=p."Id" ORDER BY m."Position") AS images,
 ARRAY(SELECT lower(t."Name") FROM "PostTags" pt JOIN "Tags" t ON t."Id"=pt."TagId" WHERE pt."PostId"=p."Id" ORDER BY t."Name") AS tags,
 (SELECT count(*) FROM "Reactions" r WHERE r."PostId"=p."Id") AS reactions,
 (SELECT count(*) FROM "Reactions" r WHERE r."PostId"=p."Id" AND r."Type"=0) AS likes,
 (SELECT count(*) FROM "Comments" c WHERE c."PostId"=p."Id") AS comments
 FROM "Posts" p JOIN "Profiles" a ON a."Id"=p."ProfileId" ORDER BY p."Id"
) p;
