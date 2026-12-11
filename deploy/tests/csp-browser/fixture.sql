INSERT INTO "Pages" ("Id","Title","Slug","Content","Status","ShowInNav","SortOrder","CreatedAt","UpdatedAt")
VALUES (81001,'CSP fixture page','csp-fixture-page','Temporary isolated fixture','Draft',false,0,now(),now());

INSERT INTO "HomelabPosts" ("Id","CategoryId","Title","Slug","Summary","Content","CreatedAt",
  "UpdatedAt","IsFeatured","IsMainLab","ReadingTimeMinutes","Status","Topic","ViewCount")
VALUES (81002,(SELECT "Id" FROM "Categories" ORDER BY "Id" LIMIT 1),'CSP topology fixture','csp-topology-fixture',
  'Synthetic network', 'Fixture text',now(),now(),false,false,1,'Draft','Other',0);
